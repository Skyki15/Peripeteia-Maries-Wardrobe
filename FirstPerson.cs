using System;
using System.Collections.Generic;
using System.Linq;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace MariesWardrobe;

/// <summary>
/// First person pieces for the outfits the game made none for (all but Sneaky, which has its lower coat and coat
/// sleeve). In first person the whole outfit is shadow-only (it would sit in front of the camera), so without these
/// she showed her bare legs and arms whatever she wore.
///
/// Each outfit mesh is read back from the graphics card once (the game's meshes are "unreadable"), and every triangle
/// is sorted by the bones it hangs on: hips, belly and legs make a LOWER piece (seen when looking down), the left and
/// the right arm a SLEEVE piece each; chest, shoulders, neck and head (collars, hoods, bonnets) are left out. The pieces
/// are new meshes with the same vertex data (copied raw, all of it: skinning, UVs, tangents) and bind poses, drawn by
/// new skinned renderers on Marie's own bones with the outfit's materials.
///
/// Each sleeve does what her own arm on that side does: the game draws her right arm in first person with its first
/// person shader (its own field of view, set per frame on the arm), and her left arm like the rest of her body. Her
/// own arm meshes are read back too, to know which arm each one is; a sleeve shows while one of hers on that side
/// shows, with the first person shader (and her arm's field of view, copied every frame) where hers has it. The sleeves
/// hang on forearm bones of their own, placed as the sleeve editor sets them for the outfit she wears (SleeveTwist).
/// </summary>
internal static class FirstPerson
{
    private sealed class Pieces
    {
        public int Outfit;
        public object Owner;                 // the model skin these are a part of (null: one of the game's outfits)
        public SkinnedMeshRenderer Source;
        public SkinnedMeshRenderer Lower;
        public readonly SkinnedMeshRenderer[] Sleeve = new SkinnedMeshRenderer[2]; // 0 left, 1 right
        public readonly bool[] SleeveFpv = new bool[2];
        public readonly SleeveRoom[] Room = new SleeveRoom[2];   // how far her forearm may turn in each sleeve
        public Il2CppReferenceArray<Material> Plain, Fpv;
    }

    private sealed class Arm
    {
        public Renderer R;
        public bool Left, Right;
    }

    private enum State { Idle, Reading, Done, Unsupported }

    internal const int Drop = 0, LowerPart = 1, LeftArm = 2, RightArm = 3;

    private static State _state = State.Idle;
    private static IntPtr _builtFor;                    // the mesh root (UpperMesh) the pieces belong to
    private static GameObject _holder;
    private static readonly Dictionary<IntPtr, Pieces> ByRenderer = new();               // outfit renderer -> its pieces
    private static readonly Dictionary<IntPtr, Mesh[]> Cache = new();                    // outfit mesh -> lower, left, right
    private static readonly Dictionary<IntPtr, (float lo, float hi, bool wrist)> TurnRoom = new(); // sleeve mesh -> how far her forearm turns in it, cuff over her wrist

    /// <summary>The worn outfit's (or model skin's) name while one of its sleeves shows in first person, else null.</summary>
    public static string SleeveKey { get; private set; }
    public static readonly bool[] SleeveShown = new bool[2];           // a sleeve of it shows on that side
    public static readonly SleeveRoom[] SleeveRooms = new SleeveRoom[2]; // ... and how far her forearm may turn in it
    private static string _wornName;
    private static readonly Dictionary<IntPtr, (float left, float right)> ArmCache = new(); // her mesh -> arm shares
    private static readonly Dictionary<IntPtr, SleeveFit.ArmShape[]> ArmShapes = new();    // her first person arm mesh -> left, right
    private static readonly HashSet<IntPtr> ArmParts = new();                               // her first person arm renderers
    private static readonly List<(int outfit, SkinnedMeshRenderer smr)> Pending = new();
    private static readonly List<SkinnedMeshRenderer> PendingBody = new();
    private static readonly List<Arm> Arms = new();
    private static readonly Dictionary<IntPtr, bool> FpvShader = new();
    private static MaterialPropertyBlock _mpb, _empty;
    private static bool _loggedArms, _loggedSleeves;
    private static readonly List<string> ColourFrom = new();

    /// <summary>True if this outfit renderer has first person pieces (then the full one stays shadow-only).</summary>
    public static bool Has(Renderer r) => r is not null && ByRenderer.ContainsKey(r.Pointer);

    /// <summary>Called while she's in first person: makes the pieces for this player once (the read takes a frame).</summary>
    public static void Ensure(playerSkins ps)
    {
        var root = Outfits.MeshRoot(ps);
        if (root is null) return;
        if (_builtFor != root.Pointer)
        {
            Reset();
            _builtFor = root.Pointer;
        }
        if (_state != State.Idle) return;
        if (Outfits.PlayerAnimator() is null) return; // her skeleton isn't set up yet (level start): next time
        if (D3D11Reader.Busy) return;                 // the model template is being read: next time
        if (!D3D11Reader.Supported)
        {
            _state = State.Unsupported;
            Plugin.L.LogWarning("First person pieces need Direct3D 11 (to read the outfit meshes back): outfits keep the simple first person look.");
            return;
        }
        Start(ps, root);
    }

    private static void Reset()
    {
        foreach (var p in ByRenderer.Values) Destroy(p);
        ByRenderer.Clear();
        Pending.Clear();
        PendingBody.Clear();
        Arms.Clear();
        _loggedArms = false;
        SleeveTwist.Reset();
        SleeveKey = null;
        if (Util.Alive(_holder)) Object.Destroy(_holder);
        _holder = null;
        if (_state != State.Unsupported) _state = State.Idle;
    }

    private static void Destroy(Pieces p)
    {
        if (Util.Alive(p.Lower)) Object.Destroy(p.Lower.gameObject);
        foreach (var s in p.Sleeve)
            if (Util.Alive(s)) Object.Destroy(s.gameObject);
    }

    private static void Start(playerSkins ps, Transform root)
    {
        Pending.Clear();
        PendingBody.Clear();
        var handled = Outfits.CameraHandledRenderers();
        var buffers = new List<IntPtr>();
        var outfitModels = new HashSet<IntPtr>();
        int n = Outfits.Count(ps);
        for (int k = 0; k < n; k++)
        {
            Il2CppReferenceArray<Renderer> rs;
            // An outfit with first person models of its own, or one the camera code dresses itself in first person
            // (Sneaky is both), keeps the game's own pieces.
            bool own = false;
            try
            {
                var m = ps.playModelList[k];
                foreach (var arr in new[] { m.thirdPersonModels, m.firstPersonModels })
                    if (arr is not null)
                        for (int j = 0; j < arr.Length; j++)
                            if (Util.Alive(arr[j])) outfitModels.Add(arr[j].transform.Pointer);
                var fpModels = m.firstPersonModels;
                if (fpModels is not null)
                    for (int j = 0; j < fpModels.Length; j++)
                        if (Util.Alive(fpModels[j])) own = true;
                rs = m.thirdPersonRenderers;
            }
            catch { continue; }
            if (rs is null) continue;
            for (int j = 0; j < rs.Length; j++)
                if (Util.Alive(rs[j]) && rs[j].TryCast<SkinnedMeshRenderer>() is not null && handled.Contains(rs[j].Pointer)) own = true;
            if (own) continue;
            for (int j = 0; j < rs.Length; j++)
            {
                var smr = Util.Alive(rs[j]) ? rs[j].TryCast<SkinnedMeshRenderer>() : null;
                if (smr is null || handled.Contains(smr.Pointer) || !Util.Alive(smr.sharedMesh)) continue;
                Pending.Add((k, smr));
                var mesh = smr.sharedMesh;
                if (!Cache.ContainsKey(mesh.Pointer)) buffers.AddRange(Buffers(mesh));
            }
        }
        // Her own body meshes (right under the mesh root, not an outfit's) and the camera's arm parts: which arm each is.
        var body = new HashSet<IntPtr>();
        void AddBody(SkinnedMeshRenderer smr)
        {
            if (smr is null || !Util.Alive(smr.sharedMesh) || !body.Add(smr.Pointer)) return;
            PendingBody.Add(smr);
            if (!ArmCache.ContainsKey(smr.sharedMesh.Pointer)) buffers.AddRange(Buffers(smr.sharedMesh));
        }
        for (int i = 0; i < root.childCount; i++)
        {
            var c = root.GetChild(i);
            if (outfitModels.Contains(c.Pointer)) continue;
            AddBody(c.GetComponent<SkinnedMeshRenderer>());
        }
        ArmParts.Clear();
        try
        {
            var parts = GameObjects.Instance?.CameraPivot?.armParts;
            if (parts is not null)
                for (int i = 0; i < parts.Length; i++)
                {
                    var smr = Util.Alive(parts[i]) ? parts[i].TryCast<SkinnedMeshRenderer>() : null;
                    if (smr is null) continue;
                    AddBody(smr);
                    // Her own first person arm (not an outfit's first person sleeve, like Sneaky's coat arms): the
                    // sleeves are fitted over it.
                    if (outfitModels.Contains(smr.transform.Pointer) || !Util.Alive(smr.sharedMesh)) continue;
                    ArmParts.Add(smr.Pointer);
                    if (!ArmShapes.ContainsKey(smr.sharedMesh.Pointer)) buffers.AddRange(Buffers(smr.sharedMesh));
                }
        }
        catch { }
        if (Pending.Count == 0)
        {
            _state = State.Done;
            return;
        }
        if (buffers.Count == 0)
        {
            Build();
            return;
        }
        D3D11Reader.Request(buffers.Distinct());
        _state = State.Reading;
    }

    /// <summary>Every frame: finishes the pieces once the graphics card has handed the meshes back.</summary>
    public static void Tick()
    {
        if (_state != State.Reading || !D3D11Reader.Done) return;
        try { Build(); }
        catch (Exception e)
        {
            Util.Warn("first-person-build", e);
            _state = State.Done;
        }
    }

    private static void Build()
    {
        _state = State.Done;
        var anim = Outfits.PlayerAnimator();
        var cats = BoneCategories(anim);
        if (cats.Count == 0)
        {
            Plugin.L.LogWarning("First person pieces: Marie's skeleton wasn't found; outfits keep the simple first person look.");
            return;
        }
        EnsureHolder();

        // Her own arms.
        Arms.Clear();
        foreach (var smr in PendingBody)
        {
            if (!Util.Alive(smr)) continue;
            var mesh = smr.sharedMesh;
            if (!ArmCache.TryGetValue(mesh.Pointer, out var share))
            {
                share = ArmShares(mesh, smr, cats);
                ArmCache[mesh.Pointer] = share;
            }
            if (share.left > 0.05f || share.right > 0.05f)
                Arms.Add(new Arm { R = smr, Left = share.left > 0.05f, Right = share.right > 0.05f });
        }

        // Her first person arms (left, right), for the sleeves to fit over.
        var armShapes = new[] { new List<SleeveFit.ArmShape>(), new List<SleeveFit.ArmShape>() };
        foreach (var smr in PendingBody)
        {
            if (!Util.Alive(smr) || !ArmParts.Contains(smr.Pointer) || !Util.Alive(smr.sharedMesh)) continue;
            var mesh = smr.sharedMesh;
            if (!ArmShapes.TryGetValue(mesh.Pointer, out var sh))
            {
                sh = Shapes(mesh, smr, cats, anim);
                ArmShapes[mesh.Pointer] = sh;
            }
            if (sh is null) continue;
            var bones = BonePointers(smr); // this renderer's bones (the cached shape's could be a level's old ones)
            for (int side = 0; side < 2; side++)
                if (sh[side] is not null)
                {
                    sh[side].BoneT = bones;
                    armShapes[side].Add(sh[side]);
                }
        }

        // The outfits' pieces.
        var notes = new List<string>();
        int made = 0;
        foreach (var (outfit, smr) in Pending)
        {
            if (!Util.Alive(smr)) continue;
            var mesh = smr.sharedMesh;
            if (!Cache.TryGetValue(mesh.Pointer, out var cut))
            {
                cut = Cut(mesh, smr, cats, anim, armShapes, out string note);
                Cache[mesh.Pointer] = cut;
                notes.Add($"{smr.name}: {note}");
            }
            if (cut.All(m => m is null)) continue;
            var p = new Pieces { Outfit = outfit, Source = smr, Plain = smr.sharedMaterials };
            if (cut[0] is not null) p.Lower = MakeRenderer(smr, cut[0], "lower", p.Plain);
            if (cut[1] is not null) p.Sleeve[0] = MakeRenderer(smr, cut[1], "left sleeve", p.Plain);
            if (cut[2] is not null) p.Sleeve[1] = MakeRenderer(smr, cut[2], "right sleeve", p.Plain);
            OwnBones(p, cut, anim);
            ByRenderer[smr.Pointer] = p;
            made++;
        }
        D3D11Reader.Clear();
        Plugin.L.LogInfo($"First person pieces for {made} outfit meshes" +
                         (notes.Count > 0 ? $": {string.Join("; ", notes)}." : " (from earlier)."));
    }

    private static void EnsureHolder()
    {
        if (Util.Alive(_holder)) return;
        var anim = Outfits.PlayerAnimator();
        var player = Util.Alive(anim) ? anim.transform : null;
        _holder = new GameObject("MariesWardrobe first person");
        if (Util.Alive(player)) _holder.transform.SetParent(player.parent ?? player, false);
    }

    /// <summary>Its sleeves on their sides' own forearm bones (SleeveTwist), with how far her forearm may turn in each.</summary>
    private static void OwnBones(Pieces p, Mesh[] cut, Animator anim)
    {
        for (int side = 0; side < 2; side++)
        {
            if (!Util.Alive(p.Sleeve[side])) continue;
            if (!SleeveTwist.Attach(p.Sleeve[side], anim, side))
                Plugin.L.LogWarning($"First person {(side == 0 ? "left" : "right")} sleeve of {p.Source?.name}: her forearm bone " +
                                    "isn't among its bones, so the sleeve editor can't move it.");
            if (cut.Length > side + 1 && cut[side + 1] is not null && TurnRoom.TryGetValue(cut[side + 1].Pointer, out var room))
                p.Room[side] = new SleeveRoom { Lo = room.lo, Hi = room.hi, Wrist = room.wrist, Known = true };
        }
    }

    /// <summary>A model skin's rigged mesh: its first person pieces (made with the model) on this player.</summary>
    public static void AddModel(Transform root, SkinnedMeshRenderer smr, Mesh[] cut, object owner, int outfit)
    {
        if (root is null || !Util.Alive(smr) || cut is null || cut.All(m => m is null)) return;
        if (_builtFor != root.Pointer)
        {
            Reset();
            _builtFor = root.Pointer;
        }
        EnsureHolder();
        var p = new Pieces { Outfit = outfit, Owner = owner, Source = smr, Plain = smr.sharedMaterials };
        if (cut.Length > 0 && cut[0] is not null) p.Lower = MakeRenderer(smr, cut[0], "lower", p.Plain);
        if (cut.Length > 1 && cut[1] is not null) p.Sleeve[0] = MakeRenderer(smr, cut[1], "left sleeve", p.Plain);
        if (cut.Length > 2 && cut[2] is not null) p.Sleeve[1] = MakeRenderer(smr, cut[2], "right sleeve", p.Plain);
        OwnBones(p, cut, Outfits.PlayerAnimator());
        ByRenderer[smr.Pointer] = p;
        if (Outfits.Current() is { } ps && Outfits.FirstPersonView() is bool fp) Show(ps, fp);
    }

    /// <summary>A model skin came off: its pieces go.</summary>
    public static void RemoveModel(object owner)
    {
        if (owner is null) return;
        foreach (var kv in ByRenderer.Where(kv => ReferenceEquals(kv.Value.Owner, owner)).ToList())
        {
            Destroy(kv.Value);
            ByRenderer.Remove(kv.Key);
        }
    }

    /// <summary>Whether these pieces belong to what she wears now (besides the outfit): a model skin's while it's worn, an outfit's while no model skin hides that part.</summary>
    private static bool Worn(Pieces p) => p.Owner is null ? !Models.Hides(p.Source) : Models.IsWorn(p.Owner);

    private static SkinnedMeshRenderer MakeRenderer(SkinnedMeshRenderer src, Mesh mesh, string what, Il2CppReferenceArray<Material> mats)
    {
        var go = new GameObject($"CSC first person {what} {src.name}");
        go.layer = src.gameObject.layer;
        go.transform.SetParent(_holder.transform, false);
        var r = go.AddComponent<SkinnedMeshRenderer>();
        r.sharedMesh = mesh;
        r.bones = src.bones;
        r.rootBone = src.rootBone;
        r.quality = src.quality;
        r.updateWhenOffscreen = true;
        r.sharedMaterials = mats;
        r.shadowCastingMode = ShadowCastingMode.Off;
        r.receiveShadows = src.receiveShadows;
        r.renderingLayerMask = src.renderingLayerMask;
        r.enabled = false;
        return r;
    }

    // ------------------------------------------------------------------ showing them

    private static bool _firstPerson;
    private static int _worn = -1;

    /// <summary>The worn outfit's lower pieces on in first person, everything else off (sleeves: see LateTick).</summary>
    public static void Show(playerSkins ps, bool firstPerson)
    {
        if (firstPerson && Outfits.OnMainMenu()) firstPerson = false; // the menu's own Marie: her pieces stay off
        _firstPerson = firstPerson;
        _worn = ps.MarieVersion;
        _wornName = Outfits.NameOf(ps, _worn);
        if (ByRenderer.Count == 0) return;
        foreach (var p in ByRenderer.Values)
        {
            bool on = firstPerson && p.Outfit == _worn && Worn(p);
            if (Util.Alive(p.Lower) && p.Lower.enabled != on) p.Lower.enabled = on;
            if (on) continue;
            foreach (var s in p.Sleeve)
                if (Util.Alive(s) && s.enabled) s.enabled = false;
        }
    }

    /// <summary>A skin went on or off: the pieces take their outfit part's materials now (sleeves rebuild theirs).</summary>
    public static void MaterialsChanged()
    {
        foreach (var p in ByRenderer.Values)
        {
            if (!Util.Alive(p.Source)) continue;
            p.Plain = p.Source.sharedMaterials;
            p.Fpv = null;
            if (Util.Alive(p.Lower)) p.Lower.sharedMaterials = p.Plain;
            for (int side = 0; side < 2; side++)
            {
                p.SleeveFpv[side] = false;
                if (Util.Alive(p.Sleeve[side]))
                {
                    p.Sleeve[side].sharedMaterials = p.Plain;
                    if (_empty is not null) p.Sleeve[side].SetPropertyBlock(_empty);
                }
            }
        }
    }

    private static bool Shown(Renderer r) =>
        Util.Alive(r) && r.enabled && r.gameObject.activeInHierarchy && (!r.forceRenderingOff || FarArms.Drawn(r)) &&
        r.shadowCastingMode != ShadowCastingMode.ShadowsOnly;

    private static bool IsFpv(Renderer r)
    {
        var m = r.sharedMaterial;
        if (!Util.Alive(m)) return false;
        if (!FpvShader.TryGetValue(m.Pointer, out bool fpv))
        {
            var sh = m.shader;
            fpv = Util.Alive(sh) && sh.name.IndexOf("FPV", StringComparison.OrdinalIgnoreCase) >= 0;
            FpvShader[m.Pointer] = fpv;
        }
        return fpv;
    }

    /// <summary>
    /// After the game's own updates (LateUpdate): each sleeve of the worn outfit shows while her own arm on that side
    /// shows, drawn the way hers is (the first person shader with her arm's field of view this frame, or plain).
    /// </summary>
    public static void LateTick()
    {
        if (ByRenderer.Count == 0) return;
        var shown = new bool[2];
        var fpv = new Renderer[2];
        foreach (var a in Arms)
        {
            if (!Shown(a.R)) continue;
            bool f = IsFpv(a.R);
            if (a.Left)
            {
                shown[0] = true;
                if (f) fpv[0] ??= a.R;
            }
            if (a.Right)
            {
                shown[1] = true;
                if (f) fpv[1] ??= a.R;
            }
        }
        if (!_loggedArms && _firstPerson)
        {
            _loggedArms = true;
            Plugin.L.LogInfo("Her arms in first person: " + (Arms.Count == 0 ? "none found" : string.Join(", ", Arms.Select(a =>
                $"{a.R.name} ({(a.Left && a.Right ? "both arms" : a.Left ? "left arm" : "right arm")}, " +
                $"{(Shown(a.R) ? "shown" : "hidden")}, {(IsFpv(a.R) ? "first person shader" : "normal shader")})"))) + ".");
        }
        _mpb ??= new MaterialPropertyBlock();
        _empty ??= new MaterialPropertyBlock();
        string outfitKey = null, modelKey = null;
        var sleeveOn = new bool[2];
        var room = new SleeveRoom[2];
        foreach (var p in ByRenderer.Values)
        {
            for (int side = 0; side < 2; side++)
            {
                var s = p.Sleeve[side];
                if (!Util.Alive(s)) continue;
                bool on = _firstPerson && p.Outfit == _worn && shown[side] && Worn(p);
                if (s.enabled != on) s.enabled = on;
                if (!on) continue;
                if (p.Owner is Skin skin) modelKey ??= skin.Name;
                else outfitKey ??= _wornName;
                sleeveOn[side] = true;
                room[side] = room[side].With(p.Room[side]);
                var refArm = fpv[side];
                if (refArm is not null && p.Fpv is null) p.Fpv = SleeveMaterials(p, refArm.sharedMaterial);
                bool useFpv = refArm is not null && p.Fpv is not null;
                if (useFpv != p.SleeveFpv[side])
                {
                    s.sharedMaterials = useFpv ? p.Fpv : p.Plain;
                    p.SleeveFpv[side] = useFpv;
                    if (!useFpv) s.SetPropertyBlock(_empty);
                }
                if (useFpv)
                {
                    try
                    {
                        refArm.GetPropertyBlock(_mpb);
                        s.SetPropertyBlock(_mpb);
                    }
                    catch { }
                    if (!_loggedSleeves)
                    {
                        _loggedSleeves = true;
                        string fov = "none";
                        try
                        {
                            if (_mpb.HasFloat("_FPVCalculatedFoV"))
                                fov = $"{_mpb.GetFloat("_FPVCalculatedFoV"):0.##}, scale {(_mpb.HasFloat("_FPV_Scale") ? _mpb.GetFloat("_FPV_Scale").ToString("0.###") : "?")}";
                        }
                        catch { }
                        Plugin.L.LogInfo($"Sleeves in first person: first person materials made from her arm '{refArm.name}' material " +
                                         $"'{refArm.sharedMaterial?.name}', colour from {string.Join(", ", ColourFrom.Distinct())}; field of view {fov}.");
                    }
                }
            }
        }
        // The sleeves' own forearm bones placed as set for what she wears (and her arms turned inside them).
        SleeveKey = modelKey ?? outfitKey;
        for (int side = 0; side < 2; side++)
        {
            SleeveShown[side] = sleeveOn[side];
            SleeveRooms[side] = room[side];
        }
        SleeveTwist.Apply(SleeveKey, sleeveOn);
    }

    /// <summary>
    /// First person materials for an outfit's sleeves: copies of her arm's first person material, given the outfit's
    /// textures and tint under every name that shader reads (the game's own builder, CameraPivot.getMaterials, copies
    /// only "_MainTex" as the colour, which the outfits leave empty: the sleeves came out magenta).
    /// </summary>
    private static Il2CppReferenceArray<Material> SleeveMaterials(Pieces p, Material template)
    {
        if (!Util.Alive(template) || p.Plain is null) return null;
        try
        {
            var res = new Il2CppReferenceArray<Material>(p.Plain.Length);
            for (int i = 0; i < p.Plain.Length; i++)
            {
                var m = p.Plain[i];
                var f = new Material(template) { name = $"CSC first person {(Util.Alive(m) ? m.name : "?")}", hideFlags = HideFlags.HideAndDontSave };
                if (Util.Alive(m))
                {
                    string from = null;
                    Texture col = null;
                    foreach (var name in new[] { "_BaseColorMap", "_MainTex", "_BaseMap", "_Albedo" })
                    {
                        var t = Tex(m, name);
                        if (t is null) continue;
                        col = t;
                        from = name;
                        break;
                    }
                    ColourFrom.Add(from ?? "none (white)");
                    if (col is null)
                        try { col = Texture2D.whiteTexture; } catch { }
                    Put(f, "_MainTex", col);
                    Put(f, "_BaseColorMap", col);
                    var nrm = Tex(m, "_NormalMap") ?? Tex(m, "_BumpMap");
                    Put(f, "_BumpMap", nrm);
                    Put(f, "_NormalMap", nrm);
                    var mask = Tex(m, "_MaskMap");
                    Put(f, "_SpecGlossMap", mask);
                    Put(f, "_MaskMap", mask);
                    Put(f, "_EmissiveColorMap", Tex(m, "_EmissiveColorMap"));
                    Color? tint = m.HasProperty("_BaseColor") ? m.GetColor("_BaseColor") : m.HasProperty("_Color") ? m.GetColor("_Color") : null;
                    if (tint is Color c)
                    {
                        if (f.HasProperty("_BaseColor")) f.SetColor("_BaseColor", c);
                        if (f.HasProperty("_Color")) f.SetColor("_Color", c);
                    }
                }
                res[i] = f;
            }
            return res;
        }
        catch (Exception e)
        {
            Util.Warn("sleeve-materials", e);
            return null;
        }
    }

    private static Texture Tex(Material m, string name)
    {
        try
        {
            if (!m.HasProperty(name)) return null;
            var t = m.GetTexture(name);
            return Util.Alive(t) ? t : null;
        }
        catch { return null; }
    }

    private static void Put(Material m, string name, Texture t)
    {
        try { if (m.HasProperty(name)) m.SetTexture(name, t); }
        catch { }
    }

    // ------------------------------------------------------------------ cutting

    /// <summary>Marie's body bones: which piece what hangs on each belongs to.</summary>
    internal static Dictionary<IntPtr, int> BoneCategories(Animator anim)
    {
        var d = new Dictionary<IntPtr, int>();
        if (anim is null || !anim.isHuman) return d;
        void Put(HumanBodyBones b, int c)
        {
            var t = anim.GetBoneTransform(b);
            if (Util.Alive(t)) d[t.Pointer] = c;
        }
        foreach (var b in new[] { HumanBodyBones.Hips, HumanBodyBones.Spine, HumanBodyBones.LeftUpperLeg, HumanBodyBones.RightUpperLeg,
                     HumanBodyBones.LeftLowerLeg, HumanBodyBones.RightLowerLeg, HumanBodyBones.LeftFoot, HumanBodyBones.RightFoot,
                     HumanBodyBones.LeftToes, HumanBodyBones.RightToes })
            Put(b, LowerPart);
        for (int b = 0; b < (int)HumanBodyBones.LastBone; b++)
        {
            var hb = (HumanBodyBones)b;
            string n = hb.ToString();
            if (n.Contains("UpperArm") || n.Contains("LowerArm") || n.EndsWith("Hand") || n.Contains("Thumb") || n.Contains("Index") ||
                n.Contains("Middle") || n.Contains("Ring") || n.Contains("Little"))
                Put(hb, n.StartsWith("Left") ? LeftArm : RightArm);
        }
        foreach (var b in new[] { HumanBodyBones.Chest, HumanBodyBones.UpperChest, HumanBodyBones.Neck, HumanBodyBones.Head,
                     HumanBodyBones.LeftShoulder, HumanBodyBones.RightShoulder, HumanBodyBones.LeftEye, HumanBodyBones.RightEye, HumanBodyBones.Jaw })
            Put(b, Drop);
        return d;
    }

    /// <summary>The piece a bone's vertices go to: its own, or the nearest body bone above it (skirt and coat bones).</summary>
    internal static int CategoryOf(Transform bone, Dictionary<IntPtr, int> cats)
    {
        for (int i = 0; i < 64 && Util.Alive(bone); i++, bone = bone.parent)
            if (cats.TryGetValue(bone.Pointer, out int c)) return c;
        return Drop;
    }

    internal static IEnumerable<IntPtr> Buffers(Mesh mesh)
    {
        int streams = 0;
        try { streams = mesh.vertexBufferCount; } catch { }
        for (int s = 0; s < streams; s++)
        {
            IntPtr p = IntPtr.Zero;
            try { p = mesh.GetNativeVertexBufferPtr(s); } catch { }
            if (p != IntPtr.Zero) yield return p;
        }
        IntPtr ib = IntPtr.Zero;
        try { ib = mesh.GetNativeIndexBufferPtr(); } catch { }
        if (ib != IntPtr.Zero) yield return ib;
    }

    /// <summary>The mesh's streams as read back, or null (with why).</summary>
    internal static byte[][] Streams(Mesh mesh, out int[] strides, out string why)
    {
        why = null;
        int n = mesh.vertexCount, streams = mesh.vertexBufferCount;
        strides = new int[Math.Max(0, streams)];
        if (n <= 0 || streams <= 0)
        {
            why = "empty";
            return null;
        }
        var data = new byte[streams][];
        for (int s = 0; s < streams; s++)
        {
            strides[s] = mesh.GetVertexBufferStride(s);
            data[s] = D3D11Reader.Get(mesh.GetNativeVertexBufferPtr(s));
            if (data[s] is null || data[s].Length < n * strides[s])
            {
                why = $"vertex data {s} couldn't be read ({D3D11Reader.Error ?? "no data"})";
                return null;
            }
        }
        return data;
    }

    /// <summary>Each vertex's piece: the one its bones pull it to most (null if the skinning can't be read).</summary>
    private static byte[] VertexPieces(Mesh mesh, SkinnedMeshRenderer smr, byte[][] data, int[] strides, Dictionary<IntPtr, int> cats, out float[] totals)
    {
        totals = new float[4];
        if (!mesh.HasVertexAttribute(VertexAttribute.BlendIndices)) return null;
        int n = mesh.vertexCount;
        var bones = smr.bones;
        int nb = bones?.Length ?? 0;
        var boneCat = new int[nb];
        for (int b = 0; b < nb; b++) boneCat[b] = CategoryOf(bones[b], cats);
        var idx = Attribute(mesh, data, strides, VertexAttribute.BlendIndices, out int idim);
        if (idx is null) return null;
        float[] wgt = null;
        int wdim = 0;
        if (mesh.HasVertexAttribute(VertexAttribute.BlendWeight)) wgt = Attribute(mesh, data, strides, VertexAttribute.BlendWeight, out wdim);
        var vcat = new byte[n];
        var sum = new float[4];
        for (int v = 0; v < n; v++)
        {
            Array.Clear(sum, 0, 4);
            for (int k = 0; k < idim; k++)
            {
                int b = (int)idx[v * idim + k];
                float w = wgt is null ? (k == 0 ? 1f : 0f) : k < wdim ? wgt[v * wdim + k] : 0f;
                if (w <= 0f || b < 0 || b >= nb) continue;
                sum[boneCat[b]] += w;
                totals[boneCat[b]] += w;
            }
            int best = Drop;
            for (int c = 1; c < 4; c++)
                if (sum[c] > sum[best]) best = c;
            vcat[v] = (byte)best;
        }
        return vcat;
    }

    /// <summary>How much of one of her own meshes hangs on her left and on her right arm (0..1 each).</summary>
    private static (float left, float right) ArmShares(Mesh mesh, SkinnedMeshRenderer smr, Dictionary<IntPtr, int> cats)
    {
        try
        {
            var data = Streams(mesh, out var strides, out _);
            if (data is null) return (0f, 0f);
            if (VertexPieces(mesh, smr, data, strides, cats, out var totals) is null) return (0f, 0f);
            float all = totals.Sum();
            return all <= 0f ? (0f, 0f) : (totals[LeftArm] / all, totals[RightArm] / all);
        }
        catch { return (0f, 0f); }
    }

    /// <summary>The lower, left sleeve and right sleeve meshes of an outfit mesh (null where it has nothing for one).</summary>
    private static unsafe Mesh[] Cut(Mesh mesh, SkinnedMeshRenderer smr, Dictionary<IntPtr, int> cats, Animator anim,
                                     List<SleeveFit.ArmShape>[] arms, out string note)
    {
        var none = new Mesh[3];
        var data = Streams(mesh, out var strides, out note);
        if (data is null) return none;
        int n = mesh.vertexCount, streams = data.Length;
        var ib = D3D11Reader.Get(mesh.GetNativeIndexBufferPtr());
        if (ib is null)
        {
            note = "triangles couldn't be read";
            return none;
        }
        Il2CppStructArray<Matrix4x4> bind;
        try { bind = mesh.bindposes; }
        catch (Exception e)
        {
            note = $"bind poses unreadable ({e.GetType().Name})";
            return none;
        }
        if (bind is null || bind.Length == 0)
        {
            note = "no bind poses";
            return none;
        }
        var vcat = VertexPieces(mesh, smr, data, strides, cats, out _);
        if (vcat is null)
        {
            note = "no skinning data";
            return none;
        }

        // Each triangle goes with the piece two of its corners belong to.
        bool wide = mesh.indexFormat == IndexFormat.UInt32;
        int isz = wide ? 4 : 2;
        int subs = mesh.subMeshCount;
        var tris = new List<int>[3][];
        for (int k = 0; k < 3; k++)
        {
            tris[k] = new List<int>[subs];
            for (int s = 0; s < subs; s++) tris[k][s] = new List<int>();
        }
        int total = 0;
        var counts = new int[3];
        for (int s = 0; s < subs; s++)
        {
            if (mesh.GetTopology(s) != MeshTopology.Triangles) continue;
            int start = (int)mesh.GetIndexStart(s), count = (int)mesh.GetIndexCount(s), bv = (int)mesh.GetBaseVertex(s);
            if ((start + count) * isz > ib.Length) continue;
            for (int t = 0; t + 2 < count; t += 3)
            {
                int a = Index(ib, start + t, wide) + bv, b = Index(ib, start + t + 1, wide) + bv, c = Index(ib, start + t + 2, wide) + bv;
                if (a >= n || b >= n || c >= n) continue;
                total++;
                for (int k = 0; k < 3; k++)
                {
                    int cat = k + 1; // lower, left arm, right arm
                    int votes = (vcat[a] == cat ? 1 : 0) + (vcat[b] == cat ? 1 : 0) + (vcat[c] == cat ? 1 : 0);
                    if (votes < 2) continue;
                    tris[k][s].Add(a);
                    tris[k][s].Add(b);
                    tris[k][s].Add(c);
                    counts[k]++;
                    break;
                }
            }
        }
        note = $"{n} vertices, {total} triangles: {counts[0]} lower, {counts[1]} left sleeve, {counts[2]} right sleeve, " +
               $"{total - counts.Sum()} left out";

        // The sleeves fitted over her first person arm on that side, with room for her forearm turning inside (see
        // SleeveFit; the sleeve editor shows it).
        var sleeveData = new byte[2][][];
        var turn = new (float lo, float hi)[2];
        var wrist = new bool[2];
        for (int side = 0; side < 2; side++)
        {
            if (tris[side + 1].All(x => x.Count == 0) || arms is null || arms[side].Count == 0) continue;
            try
            {
                sleeveData[side] = FitSleeve(mesh, smr, data, strides, bind, tris[side + 1], arms[side], anim, side, out int moved, out float most,
                                             out turn[side].lo, out turn[side].hi, out wrist[side]);
                if (sleeveData[side] is not null || turn[side].hi > turn[side].lo || wrist[side])
                    note += $"; {(side == 0 ? "left" : "right")} sleeve fitted over her arm ({moved} points out by up to {most * SleeveFit.ForearmCm:0.#} cm, " +
                            $"her forearm turns in it {turn[side].lo:0} to {turn[side].hi:0} degrees" +
                            $"{(wrist[side] ? ", its cuff covers her wrist" : "")})";
            }
            catch (Exception e) { Util.Warn("sleeve-fit", e); }
        }

        Mesh Make(List<int>[] part, string what, byte[][] src = null)
        {
            if (part.All(x => x.Count == 0)) return null;
            src ??= data;
            var m = new Mesh { name = $"{mesh.name} (first person {what})" };
            m.hideFlags = HideFlags.HideAndDontSave;
            m.SetVertexBufferParams(n, mesh.GetVertexAttributes());
            for (int s = 0; s < streams; s++)
                fixed (byte* p = src[s])
                    m.InternalSetVertexBufferData(s, (IntPtr)p, 0, 0, n * strides[s], 1, MeshUpdateFlags.DontRecalculateBounds | MeshUpdateFlags.DontValidateIndices);
            if (n > 65535) m.indexFormat = IndexFormat.UInt32;
            m.subMeshCount = subs;
            for (int s = 0; s < subs; s++) m.SetTriangles(new Il2CppStructArray<int>(part[s].ToArray()), s, false, 0);
            m.bindposes = bind;
            m.bounds = mesh.bounds;
            return m;
        }
        var res = new[] { Make(tris[0], "lower"), Make(tris[1], "left sleeve", sleeveData[0]), Make(tris[2], "right sleeve", sleeveData[1]) };
        for (int side = 0; side < 2; side++)
            if (res[side + 1] is not null && (turn[side].hi > turn[side].lo || wrist[side]))
                TurnRoom[res[side + 1].Pointer] = (turn[side].lo, turn[side].hi, wrist[side]);
        return res;
    }

    /// <summary>
    /// The outfit mesh's vertex data with this sleeve pushed out where her arm comes too close (only the positions differ),
    /// or null if it fits already or can't be checked. <paramref name="turnLo"/> to <paramref name="turnHi"/>: how far her
    /// forearm can turn inside it (degrees; both 0 if not at all or not checked). <paramref name="coversWrist"/>: its cuff
    /// hides her wrist (see SleeveFit.CoversWrist).
    /// </summary>
    private static byte[][] FitSleeve(Mesh mesh, SkinnedMeshRenderer smr, byte[][] data, int[] strides, Il2CppStructArray<Matrix4x4> bind,
                                      List<int>[] part, List<SleeveFit.ArmShape> arms, Animator anim, int side, out int moved, out float most,
                                      out float turnLo, out float turnHi, out bool coversWrist)
    {
        moved = 0;
        most = 0f;
        turnLo = turnHi = 0f;
        coversWrist = false;
        if (anim is null || !mesh.HasVertexAttribute(VertexAttribute.Position) ||
            mesh.GetVertexAttributeFormat(VertexAttribute.Position) != VertexAttributeFormat.Float32) return null;
        var bones = BonePointers(smr);
        var chain = new int[3];
        var which = side == 0
            ? new[] { HumanBodyBones.LeftUpperArm, HumanBodyBones.LeftLowerArm, HumanBodyBones.LeftHand }
            : new[] { HumanBodyBones.RightUpperArm, HumanBodyBones.RightLowerArm, HumanBodyBones.RightHand };
        for (int k = 0; k < 3; k++)
        {
            var t = anim.GetBoneTransform(which[k]);
            chain[k] = Util.Alive(t) ? Array.IndexOf(bones, t.Pointer) : -1;
            if (chain[k] < 0) return null;
        }
        var pos = Attribute(mesh, data, strides, VertexAttribute.Position, out int dim);
        if (pos is null || dim != 3) return null;
        var meshBind = new double[bind.Length][];
        for (int i = 0; i < bind.Length; i++) meshBind[i] = MathD.FromUnity(bind[i]);
        coversWrist = SleeveFit.CoversWrist(pos, part, bones, meshBind, chain, arms);
        var fitted = SleeveFit.Fit(pos, part, bones, meshBind, chain, arms, out moved, out most, out turnLo, out turnHi);
        if (fitted is null) return null;
        int stream = mesh.GetVertexAttributeStream(VertexAttribute.Position), offset = mesh.GetVertexAttributeOffset(VertexAttribute.Position);
        int n = mesh.vertexCount, stride = strides[stream];
        var buf = (byte[])data[stream].Clone();
        for (int v = 0; v < n; v++)
            for (int k = 0; k < 3; k++)
                BitConverter.TryWriteBytes(new Span<byte>(buf, v * stride + offset + k * 4, 4), fitted[v * 3 + k]);
        var res = (byte[][])data.Clone();
        res[stream] = buf;
        return res;
    }

    /// <summary>A renderer's bones as pointers (zero where one is missing).</summary>
    private static IntPtr[] BonePointers(SkinnedMeshRenderer smr)
    {
        var bones = smr.bones;
        var res = new IntPtr[bones?.Length ?? 0];
        for (int i = 0; i < res.Length; i++) res[i] = Util.Alive(bones[i]) ? bones[i].Pointer : IntPtr.Zero;
        return res;
    }

    /// <summary>One of her first person arm meshes as read back: its triangles on the left and on the right arm (null where none).</summary>
    private static SleeveFit.ArmShape[] Shapes(Mesh mesh, SkinnedMeshRenderer smr, Dictionary<IntPtr, int> cats, Animator anim)
    {
        try
        {
            var data = Streams(mesh, out var strides, out _);
            var ib = D3D11Reader.Get(mesh.GetNativeIndexBufferPtr());
            if (data is null || ib is null || !mesh.HasVertexAttribute(VertexAttribute.BlendIndices)) return null;
            var vcat = VertexPieces(mesh, smr, data, strides, cats, out _);
            var pos = Attribute(mesh, data, strides, VertexAttribute.Position, out int pd);
            var idx = Attribute(mesh, data, strides, VertexAttribute.BlendIndices, out int idim);
            float[] wgt = null;
            int wdim = 0;
            if (mesh.HasVertexAttribute(VertexAttribute.BlendWeight)) wgt = Attribute(mesh, data, strides, VertexAttribute.BlendWeight, out wdim);
            if (vcat is null || pos is null || pd < 3 || idx is null) return null;

            // Her hands' bones and everything under them (fingers): what turns with her wrists. Her forearms' bones and
            // what's under them but not on her hands: what turns with her forearms only.
            var hands = new HashSet<IntPtr>();
            var forearms = new HashSet<IntPtr>();
            foreach (var (hb, set) in new[] { (HumanBodyBones.LeftHand, hands), (HumanBodyBones.RightHand, hands),
                         (HumanBodyBones.LeftLowerArm, forearms), (HumanBodyBones.RightLowerArm, forearms) })
            {
                var t = anim is null ? null : anim.GetBoneTransform(hb);
                if (Util.Alive(t)) set.Add(t.Pointer);
            }
            var bones = smr.bones;
            var onHand = new bool[bones?.Length ?? 0];
            var onFore = new bool[onHand.Length];
            for (int i = 0; i < onHand.Length; i++)
            {
                var t = bones[i];
                for (int k = 0; k < 64 && Util.Alive(t) && !onHand[i] && !onFore[i]; k++, t = t.parent)
                {
                    onHand[i] = hands.Contains(t.Pointer);
                    onFore[i] = !onHand[i] && forearms.Contains(t.Pointer);
                }
            }

            int n = mesh.vertexCount;
            var p = new System.Numerics.Vector3[n];
            var main = new int[n];
            var hand = new float[n];
            var fore = new float[n];
            for (int v = 0; v < n; v++)
            {
                p[v] = new System.Numerics.Vector3(pos[v * pd], pos[v * pd + 1], pos[v * pd + 2]);
                float best = -1f;
                for (int k = 0; k < idim; k++)
                {
                    float w = wgt is null ? (k == 0 ? 1f : 0f) : k < wdim ? wgt[v * wdim + k] : 0f;
                    int b = (int)idx[v * idim + k];
                    if (w > best)
                    {
                        best = w;
                        main[v] = b;
                    }
                    if (w > 0f && b >= 0 && b < onHand.Length && onHand[b]) hand[v] += w;
                    if (w > 0f && b >= 0 && b < onFore.Length && onFore[b]) fore[v] += w;
                }
            }
            var bp = mesh.bindposes;
            var binds = new double[bp?.Length ?? 0][];
            for (int i = 0; i < binds.Length; i++) binds[i] = MathD.FromUnity(bp[i]);
            bool wide = mesh.indexFormat == IndexFormat.UInt32;
            int isz = wide ? 4 : 2;
            var sides = new[] { new List<int>(), new List<int>() };
            for (int s = 0; s < mesh.subMeshCount; s++)
            {
                if (mesh.GetTopology(s) != MeshTopology.Triangles) continue;
                int start = (int)mesh.GetIndexStart(s), count = (int)mesh.GetIndexCount(s), bv = (int)mesh.GetBaseVertex(s);
                if ((start + count) * isz > ib.Length) continue;
                for (int t = 0; t + 2 < count; t += 3)
                {
                    int a = Index(ib, start + t, wide) + bv, b = Index(ib, start + t + 1, wide) + bv, c = Index(ib, start + t + 2, wide) + bv;
                    if (a >= n || b >= n || c >= n) continue;
                    for (int side = 0; side < 2; side++)
                    {
                        int cat = side == 0 ? LeftArm : RightArm;
                        if ((vcat[a] == cat ? 1 : 0) + (vcat[b] == cat ? 1 : 0) + (vcat[c] == cat ? 1 : 0) < 2) continue;
                        sides[side].Add(a);
                        sides[side].Add(b);
                        sides[side].Add(c);
                    }
                }
            }
            var res = new SleeveFit.ArmShape[2];
            for (int side = 0; side < 2; side++)
                if (sides[side].Count > 0)
                    res[side] = new SleeveFit.ArmShape { Name = smr.name, Pos = p, Tris = sides[side].ToArray(), Bone = main, Fore = fore, Hand = hand, Bind = binds };
            return res[0] is null && res[1] is null ? null : res;
        }
        catch (Exception e)
        {
            Util.Warn("arm-shape", e);
            return null;
        }
    }

    internal static int Index(byte[] ib, int i, bool wide) => wide ? (int)BitConverter.ToUInt32(ib, i * 4) : BitConverter.ToUInt16(ib, i * 2);

    /// <summary>A vertex attribute's components for every vertex (as numbers), from the raw stream data.</summary>
    internal static float[] Attribute(Mesh mesh, byte[][] data, int[] strides, VertexAttribute a, out int dim)
    {
        dim = mesh.GetVertexAttributeDimension(a);
        int stream = mesh.GetVertexAttributeStream(a);
        int offset = mesh.GetVertexAttributeOffset(a);
        var fmt = mesh.GetVertexAttributeFormat(a);
        int size = Size(fmt);
        int n = mesh.vertexCount;
        if (size == 0 || stream < 0 || stream >= data.Length || dim <= 0) return null;
        var buf = data[stream];
        int stride = strides[stream];
        if ((n - 1) * stride + offset + dim * size > buf.Length) return null;
        var r = new float[n * dim];
        for (int v = 0; v < n; v++)
        {
            int o = v * stride + offset;
            for (int k = 0; k < dim; k++) r[v * dim + k] = Comp(buf, o + k * size, fmt);
        }
        return r;
    }

    private static int Size(VertexAttributeFormat f) => f switch
    {
        VertexAttributeFormat.Float32 or VertexAttributeFormat.UInt32 or VertexAttributeFormat.SInt32 => 4,
        VertexAttributeFormat.Float16 or VertexAttributeFormat.UNorm16 or VertexAttributeFormat.SNorm16 or VertexAttributeFormat.UInt16 or VertexAttributeFormat.SInt16 => 2,
        VertexAttributeFormat.UNorm8 or VertexAttributeFormat.SNorm8 or VertexAttributeFormat.UInt8 or VertexAttributeFormat.SInt8 => 1,
        _ => 0
    };

    private static float Comp(byte[] b, int o, VertexAttributeFormat f) => f switch
    {
        VertexAttributeFormat.Float32 => BitConverter.ToSingle(b, o),
        VertexAttributeFormat.Float16 => (float)BitConverter.ToHalf(b, o),
        VertexAttributeFormat.UNorm8 => b[o] / 255f,
        VertexAttributeFormat.SNorm8 => Math.Max((sbyte)b[o] / 127f, -1f),
        VertexAttributeFormat.UNorm16 => BitConverter.ToUInt16(b, o) / 65535f,
        VertexAttributeFormat.SNorm16 => Math.Max(BitConverter.ToInt16(b, o) / 32767f, -1f),
        VertexAttributeFormat.UInt8 => b[o],
        VertexAttributeFormat.SInt8 => (sbyte)b[o],
        VertexAttributeFormat.UInt16 => BitConverter.ToUInt16(b, o),
        VertexAttributeFormat.SInt16 => BitConverter.ToInt16(b, o),
        VertexAttributeFormat.UInt32 => BitConverter.ToUInt32(b, o),
        VertexAttributeFormat.SInt32 => BitConverter.ToInt32(b, o),
        _ => 0f
    };
}

/// <summary>How far her forearm may turn inside a first person sleeve (degrees, from SleeveFit), and if its cuff covers her wrist.</summary>
internal struct SleeveRoom
{
    public float Lo, Hi;
    public bool Wrist, Known;

    /// <summary>Both sleeves on a side together: only the turns both leave room for; the cuff covers her wrist if either does.</summary>
    public SleeveRoom With(SleeveRoom o)
    {
        if (!o.Known) return this;
        if (!Known) return o;
        return new SleeveRoom { Lo = Math.Max(Lo, o.Lo), Hi = Math.Min(Hi, o.Hi), Wrist = Wrist || o.Wrist, Known = true };
    }
}
