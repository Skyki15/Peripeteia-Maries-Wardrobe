using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using MariesWardrobe.Gltf;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace MariesWardrobe;

/// <summary>A model skin's meshes and materials, made once from its file: in Marie's rest pose, in her mesh root's space.</summary>
internal sealed class ModelData
{
    public string File;
    public DateTime Stamp;
    public readonly List<ModelPart> Parts = new();
    public readonly List<Material> Materials = new();
    public readonly List<Texture2D> Textures = new();
    public readonly HashSet<string> Replaces = new(StringComparer.OrdinalIgnoreCase); // her parts it has a mesh of the same name for
    public string Note;

    public void Destroy()
    {
        foreach (var p in Parts)
        {
            if (Util.Alive(p.Mesh)) Object.Destroy(p.Mesh);
            if (p.Pieces is not null)
                foreach (var m in p.Pieces)
                    if (Util.Alive(m)) Object.Destroy(m);
        }
        foreach (var m in Materials)
            if (Util.Alive(m)) Object.Destroy(m);
        foreach (var t in Textures)
            if (Util.Alive(t)) Object.Destroy(t);
        Parts.Clear();
        Materials.Clear();
        Textures.Clear();
    }
}

internal sealed class ModelPart
{
    public string Name;
    public Mesh Mesh;
    public bool Skinned;
    public string[] Bones;          // skinned: the bone (rig name) of each of the mesh's bone slots
    public string Bone;             // not skinned: the bone (rig name) it hangs on
    public string Follow;           // not skinned: her part it replaces and hangs on (path under her mesh root), or null
    public Material[] Materials;    // one per sub-mesh
    public Mesh[] Pieces;           // skinned: first person lower, left sleeve, right sleeve (null where nothing)
    public bool Lower;              // not skinned: hangs below her chest (stays seen in first person)
}

/// <summary>
/// Model skins: a skin folder with a glTF model (.glb or .gltf, made in Blender on the template's skeleton, see
/// SKINS-GUIDE.txt). Its meshes are drawn on Marie's own bones while the skin is worn: rigged meshes as skinned
/// meshes (bones matched by name), meshes parented to a bone hang on that bone. Her parts listed in skin.txt's
/// "hide =" (or that the model has a mesh of the same name for) are hidden meanwhile.
///
/// Placing: the model's meshes are taken in its bind pose (each vertex through its bones' place and inverse bind
/// matrices), which is Marie's rest pose when the model was made on the template, and bound with the bind poses of her
/// own meshes - so it doesn't matter how Blender turned the bones on import. In first person the model's rigged
/// meshes are shadow-only and get first person pieces (lower body, sleeves) like the outfits.
/// </summary>
internal static class Models
{
    private sealed class Worn
    {
        public Skin Skin;
        public IntPtr Root;
        public GameObject Holder;
        public readonly List<(ModelPart part, Renderer r)> Renderers = new();
        public readonly List<GameObject> Objects = new();
        public readonly List<(Renderer r, bool was)> Hidden = new();
        public readonly HashSet<IntPtr> HiddenSet = new();
    }

    private static Worn _worn;

    public static bool IsWorn(object owner) => _worn is not null && owner is not null && ReferenceEquals(_worn.Skin, owner);

    /// <summary>One of her parts the worn model skin hides.</summary>
    public static bool Hides(Renderer r) => _worn is not null && r is not null && _worn.HiddenSet.Contains(r.Pointer);

    // ------------------------------------------------------------------ on Marie

    public static void Wear(playerSkins ps, Skin skin, int outfit)
    {
        TakeOff();
        if (skin is null || (skin.Model is null && skin.Hide.Count == 0)) return;
        var rig = Rig.Of(ps);
        if (rig is null || rig.Bones.Count == 0)
        {
            Plugin.L.LogWarning($"Model skin '{skin.Name}': Marie's skeleton wasn't found, so the model isn't shown.");
            return;
        }
        var data = skin.Model is not null ? DataFor(skin, rig) : null;
        var w = new Worn { Skin = skin, Root = rig.Root.Pointer };
        w.Holder = new GameObject("CSC models") { layer = rig.Layer };
        w.Holder.transform.SetParent(rig.Root, false);
        var bones = rig.Bones.ToArray();
        foreach (var part in data?.Parts ?? new List<ModelPart>())
        {
            var r = Place(part, bones, rig, rig.Root, w.Holder.transform, rig.Layer, rig.RenderingLayerMask, out var go);
            if (r is null) continue;
            w.Renderers.Add((part, r));
            if (go.transform.parent?.Pointer != w.Holder.transform.Pointer) w.Objects.Add(go);
        }
        var names = HideNames(skin, data);
        foreach (var r in rig.Renderers)
        {
            if (!Util.Alive(r) || !Matches(r.transform, rig.Root, names)) continue;
            w.Hidden.Add((r, r.forceRenderingOff && !FarArms.Drawn(r)));
            w.HiddenSet.Add(r.Pointer);
            r.forceRenderingOff = true;
        }
        _worn = w;
        foreach (var (part, r) in w.Renderers)
            if (part.Skinned && part.Pieces is not null && r.TryCast<SkinnedMeshRenderer>() is { } smr)
                FirstPerson.AddModel(rig.Root, smr, part.Pieces, skin, outfit);
        if (Outfits.FirstPersonView() is bool fp) KeepView(fp);
        var hidden = w.Hidden.Select(h => h.r.name).Distinct().ToList();
        Plugin.L.LogInfo($"Model skin '{skin.Name}' on Marie: {w.Renderers.Count} part(s) ({string.Join(", ", w.Renderers.Select(x => x.part.Name))})" +
                         (hidden.Count > 0 ? $"; hides {string.Join(", ", hidden)}" : "") +
                         (names.Count > 0 && hidden.Count == 0 ? $"; nothing of hers is called {string.Join(", ", names)} (see Templates\\_parts.txt)" : "") + ".");
    }

    public static void TakeOff()
    {
        var w = _worn;
        if (w is null) return;
        _worn = null;
        try { FirstPerson.RemoveModel(w.Skin); }
        catch (Exception e) { Util.Warn("model-off", e); }
        foreach (var (r, was) in w.Hidden)
            if (Util.Alive(r)) r.forceRenderingOff = was;
        foreach (var go in w.Objects)
            if (Util.Alive(go)) Object.Destroy(go);
        if (Util.Alive(w.Holder)) Object.Destroy(w.Holder);
    }

    /// <summary>
    /// The worn model set up for the view: in first person its rigged meshes are shadow-only (their first person
    /// pieces show instead), and so are the parts hanging on a bone above her hips; in third person all are seen.
    /// </summary>
    public static void KeepView(bool fp)
    {
        if (_worn is null) return;
        bool menu = fp && Outfits.OnMainMenu(); // the menu's own Marie is hidden: so is all of the model
        foreach (var (part, r) in _worn.Renderers)
        {
            if (!Util.Alive(r)) continue;
            var mode = fp && (menu || part.Skinned || !part.Lower) ? ShadowCastingMode.ShadowsOnly : ShadowCastingMode.TwoSided;
            if (r.shadowCastingMode != mode) r.shadowCastingMode = mode;
        }
    }

    /// <summary>The model's parts as renderers on a skeleton (Marie's own, or the preview copy's).</summary>
    private static Renderer Place(ModelPart part, Transform[] bones, Rig rig, Transform root, Transform holder, int layer, uint renderingLayers, out GameObject go)
    {
        go = null;
        var materials = new Il2CppReferenceArray<Material>(part.Materials.Length);
        for (int i = 0; i < part.Materials.Length; i++) materials[i] = part.Materials[i];
        Transform Bone(string name)
        {
            int i = rig.Find(name);
            if (i < 0 || i >= bones.Length || !Util.Alive(bones[i])) i = rig.Hips;
            return i >= 0 && i < bones.Length ? bones[i] : null;
        }
        if (part.Skinned)
        {
            go = new GameObject($"CSC {part.Name}") { layer = layer };
            go.transform.SetParent(holder, false);
            var smr = go.AddComponent<SkinnedMeshRenderer>();
            var b = new Il2CppReferenceArray<Transform>(part.Bones.Length);
            for (int i = 0; i < part.Bones.Length; i++) b[i] = Bone(part.Bones[i]);
            smr.bones = b;
            var rootBone = Util.Alive(rig.RootBone) && rig.Index.TryGetValue(rig.RootBone.Pointer, out int ri) && ri < bones.Length ? bones[ri] : Bone(null);
            smr.rootBone = rootBone;
            smr.sharedMesh = part.Mesh;
            smr.quality = SkinQuality.Bone4;
            smr.updateWhenOffscreen = true;
            smr.sharedMaterials = materials;
            smr.shadowCastingMode = ShadowCastingMode.TwoSided;
            smr.receiveShadows = true;
            smr.renderingLayerMask = renderingLayers;
            return smr;
        }
        Transform bone = null;
        if (part.Follow is not null && Util.Alive(root))
            try { bone = root.Find(part.Follow); } catch { bone = null; }
        if (!Util.Alive(bone)) bone = Bone(part.Bone);
        if (bone is null) return null;
        go = new GameObject($"CSC {part.Name}") { layer = layer };
        go.transform.SetParent(bone, false);
        var mf = go.AddComponent<MeshFilter>();
        mf.sharedMesh = part.Mesh;
        var mr = go.AddComponent<MeshRenderer>();
        mr.sharedMaterials = materials;
        mr.shadowCastingMode = ShadowCastingMode.TwoSided;
        mr.receiveShadows = true;
        mr.renderingLayerMask = renderingLayers;
        return mr;
    }

    // ------------------------------------------------------------------ the preview's copy

    /// <summary>The model on the preview's copy of Marie (bones found by the same paths), and which of the copy's parts it hides.</summary>
    public static List<Renderer> PlaceOnCopy(playerSkins ps, Skin skin, Transform copyRoot, int layer, IEnumerable<Renderer> copyParts, List<Renderer> hide)
    {
        var list = new List<Renderer>();
        var rig = Rig.Of(ps);
        if (rig is null || skin is null || (skin.Model is null && skin.Hide.Count == 0)) return list;
        var data = skin.Model is not null ? DataFor(skin, rig) : null;
        var bones = new Transform[rig.Bones.Count];
        for (int i = 0; i < bones.Length; i++)
        {
            string rel = Util.RelPath(rig.Root, rig.Bones[i]);
            bones[i] = string.IsNullOrEmpty(rel) ? null : copyRoot.Find(rel);
        }
        var holder = new GameObject("CSC models") { layer = layer };
        holder.transform.SetParent(copyRoot, false);
        foreach (var part in data?.Parts ?? new List<ModelPart>())
        {
            var r = Place(part, bones, rig, copyRoot, holder.transform, layer, rig.RenderingLayerMask, out _);
            if (r is null) continue;
            r.shadowCastingMode = ShadowCastingMode.Off;
            r.receiveShadows = false;
            list.Add(r);
        }
        var names = HideNames(skin, data);
        foreach (var r in copyParts)
            if (Util.Alive(r) && Matches(r.transform, copyRoot, names)) hide.Add(r);
        return list;
    }

    // ------------------------------------------------------------------ hiding her parts

    private static HashSet<string> HideNames(Skin skin, ModelData data)
    {
        var names = new HashSet<string>(skin.Hide, StringComparer.OrdinalIgnoreCase);
        if (data is not null) names.UnionWith(data.Replaces);
        return names;
    }

    /// <summary>A part of hers whose own name, or the name of something it hangs under (an outfit's model), is listed.</summary>
    private static bool Matches(Transform t, Transform root, HashSet<string> names)
    {
        if (names.Count == 0) return false;
        for (int i = 0; i < 64 && Util.Alive(t) && t.Pointer != root.Pointer; i++, t = t.parent)
            if (names.Contains(t.name)) return true;
        return false;
    }

    // ------------------------------------------------------------------ building

    private static ModelData DataFor(Skin skin, Rig rig)
    {
        DateTime stamp;
        try { stamp = System.IO.File.GetLastWriteTimeUtc(skin.Model); }
        catch { stamp = DateTime.MinValue; }
        if (skin.ModelData is not null && skin.ModelData.Stamp == stamp) return skin.ModelData;
        skin.ModelData?.Destroy();
        skin.ModelData = null;
        try { skin.ModelData = Build(skin, rig, stamp); }
        catch (Exception e)
        {
            Plugin.L.LogWarning($"Model skin '{skin.Name}': {Path.GetFileName(skin.Model)} couldn't be made into a model ({e.GetType().Name}: {e.Message}).");
            skin.ModelData = null;
        }
        return skin.ModelData;
    }

    private static ModelData Build(Skin skin, Rig rig, DateTime stamp)
    {
        var t0 = DateTime.UtcNow;
        GltfScene s;
        try { s = GltfReader.Load(skin.Model); }
        catch (Exception e)
        {
            Plugin.L.LogWarning($"Model skin '{skin.Name}': {Path.GetFileName(skin.Model)} couldn't be read ({e.Message}).");
            return null;
        }
        foreach (var msg in s.Warnings) Plugin.L.LogWarning($"Model skin '{skin.Name}': {msg}.");
        var data = new ModelData { File = skin.Model, Stamp = stamp };

        // Where every node sits (glTF space), and glTF space -> her mesh root's space (X mirrored, out of export space).
        int nn = s.Nodes.Count;
        var global = new double[nn][];
        double[] Global(int i, int depth = 0)
        {
            if (global[i] is not null) return global[i];
            var n = s.Nodes[i];
            var local = MathD.Trs(n.T, n.R, n.S);
            global[i] = n.Parent >= 0 && depth < 256 ? MathD.Mul(Global(n.Parent, depth + 1), local) : local;
            return global[i];
        }
        var mirror = MathD.Identity();
        mirror[0] = -1;
        var toRoot = MathD.Mul(rig.FromExport, mirror);

        // Which of her bones each node stands for: its own name, or the nearest node above it that is one of hers.
        var rigOf = new int[nn];
        for (int i = 0; i < nn; i++) rigOf[i] = -2;
        var strangers = new List<string>();
        int RigOf(int i, int depth = 0)
        {
            if (rigOf[i] != -2) return rigOf[i];
            int own = rig.Find(s.Nodes[i].Name);
            rigOf[i] = own >= 0 ? own : s.Nodes[i].Parent >= 0 && depth < 256 ? RigOf(s.Nodes[i].Parent, depth + 1) : -1;
            return rigOf[i];
        }
        int Above(int i)
        {
            int p = s.Nodes[i].Parent;
            return p >= 0 ? RigOf(p) : -1;
        }

        // Her first person categories per bone (lower body, left arm, right arm, or left out).
        var cats = FirstPerson.BoneCategories(Outfits.PlayerAnimator());
        var catOf = new int[rig.Bones.Count];
        for (int i = 0; i < catOf.Length; i++) catOf[i] = cats.Count > 0 ? FirstPerson.CategoryOf(rig.Bones[i], cats) : FirstPerson.Drop;

        // Materials (the last one for parts without a material).
        var texCache = new Dictionary<string, Texture2D>();
        Material fallback = null;
        foreach (var r in rig.Renderers)
            if (Util.Alive(r) && Util.Alive(r.sharedMaterial)) { fallback = r.sharedMaterial; break; }
        var mats = new Material[s.Materials.Count + 1];
        // A material named like one of hers (the template's, e.g. her see-through eyes) is a copy of hers with the
        // model's picture: her shader, see-through drawing and draw order stay as the game has them.
        var hers = ModelMaterials.HerMaterials(rig.Renderers);
        var asHers = new List<string>();
        for (int i = 0; i <= s.Materials.Count; i++)
        {
            var g = i < s.Materials.Count ? s.Materials[i] : ModelMaterials.Default;
            var her = i < s.Materials.Count ? ModelMaterials.HerMaterial(hers, g.Name) : null;
            mats[i] = her is not null ? ModelMaterials.MakeFromHers(her, g, s, skin.Name, texCache, data.Textures) : null;
            if (mats[i] is not null) asHers.Add(g.Name);
            else mats[i] = ModelMaterials.Make(g, s, skin.Name, fallback, texCache, data.Textures);
        }
        if (asHers.Count > 0)
            Plugin.L.LogInfo($"Model skin '{skin.Name}': {asHers.Count} material(s) named like hers copy her own " +
                             $"({string.Join(", ", asHers.Distinct().Take(10))}{(asHers.Distinct().Count() > 10 ? ", ..." : "")}).");
        foreach (var m in mats)
            if (m is not null) data.Materials.Add(m);
        Material MatOf(int i) => i >= 0 && i < s.Materials.Count && mats[i] is not null ? mats[i] : mats[s.Materials.Count];

        // Her part names (a mesh named like one replaces it).
        var partNames = new HashSet<string>(rig.Renderers.Where(Util.Alive).Select(r => r.name), StringComparer.OrdinalIgnoreCase);
        // Her parts that aren't skinned and aren't bones (her pupils, which the game moves to where she looks; pins):
        // a mesh replacing one hangs on it, so it moves with it.
        var rigidParts = new Dictionary<string, Transform>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in rig.Renderers)
            if (Util.Alive(r) && r.TryCast<SkinnedMeshRenderer>() is null && !rig.Index.ContainsKey(r.transform.Pointer) && !rigidParts.ContainsKey(r.name))
                rigidParts[r.name] = r.transform;
        var follows = new List<string>();
        double worst = 0;
        string worstBone = null;
        int verts = 0;
        var notes = new List<string>();
        for (int ni = 0; ni < nn; ni++)
        {
            var node = s.Nodes[ni];
            if (node.Mesh < 0) continue;
            var gm = s.Meshes[node.Mesh];
            if (gm.Primitives.All(p => p.VertexCount == 0 || p.Indices is null || p.Indices.Length == 0)) continue;
            string name = string.IsNullOrEmpty(node.Name) ? gm.Name : node.Name;
            string bare = System.Text.RegularExpressions.Regex.Replace(name, @"\.\d{3}$", "");
            if (partNames.Contains(bare)) data.Replaces.Add(bare);
            ModelPart part;
            if (rigidParts.TryGetValue(bare, out var herPart))
            {
                // Her rest place of that part, and the model mesh's own place (a rigged one: through its main bone).
                var partRest = rig.RestOf(herPart, out int partBone);
                double[] meshAt = MathD.Mul(toRoot, Global(ni));
                if (node.Skin >= 0 && node.Skin < s.Skins.Count)
                {
                    var sk = s.Skins[node.Skin];
                    int j = MainJoint(gm, sk.Joints.Count);
                    if (j >= 0)
                    {
                        var ibm = sk.InverseBind is not null ? MathD.FromFloats(sk.InverseBind, j * 16) : MathD.Identity();
                        meshAt = MathD.Mul(MathD.Mul(toRoot, Global(sk.Joints[j])), ibm);
                    }
                }
                int hang = rig.BoundBone(partBone >= 0 ? partBone : rig.Hips);
                part = Rigid(gm, name, MathD.Mul(MathD.Inverse(partRest), meshAt), rig, hang, catOf, MatOf);
                if (part is not null)
                {
                    part.Follow = Util.RelPath(rig.Root, herPart);
                    follows.Add(bare);
                }
            }
            else if (node.Skin >= 0 && node.Skin < s.Skins.Count)
                part = Skinned(s, ni, gm, name, s.Skins[node.Skin], Global, RigOf, toRoot, rig, catOf, MatOf, ref worst, ref worstBone, strangers);
            else
            {
                int bone = Above(ni);
                if (bone < 0)
                {
                    bone = rig.Hips;
                    notes.Add($"'{name}' isn't rigged or parented to one of her bones: it hangs on her hips");
                }
                bone = rig.BoundBone(bone);
                part = Rigid(gm, name, MathD.Mul(MathD.Inverse(rig.Rest[bone]), toRoot, Global(ni)), rig, bone, catOf, MatOf);
            }
            if (part is null) continue;
            data.Parts.Add(part);
            verts += part.Mesh.vertexCount;
        }
        if (follows.Count > 0)
            Plugin.L.LogInfo($"Model skin '{skin.Name}': {string.Join(", ", follows.Distinct())} hang on her own parts of that name and move with them (her pupils follow her look).");
        if (strangers.Count > 0)
            notes.Add($"bones that aren't hers: {string.Join(", ", strangers.Distinct().Take(8))}{(strangers.Distinct().Count() > 8 ? ", ..." : "")} " +
                      "(what hangs on them follows the nearest of her bones above them)");
        if (worstBone is not null && worst > 0.03)
            notes.Add($"its skeleton isn't where hers is (bone '{worstBone}' is {worst * 100:0} cm off): was the armature moved or scaled, " +
                      "or exported with other axes (+Y Up)? The model is placed by its own skeleton");
        foreach (var n in notes) Plugin.L.LogWarning($"Model skin '{skin.Name}': {n}.");
        data.Note = $"{data.Parts.Count} part(s), {verts} vertices, {data.Materials.Count} material(s), {data.Textures.Count} texture(s)";
        Plugin.L.LogInfo($"Model skin '{skin.Name}' made from {Path.GetFileName(skin.Model)}: {data.Note}" +
                         (data.Replaces.Count > 0 ? $"; replaces {string.Join(", ", data.Replaces)}" : "") +
                         $" ({(DateTime.UtcNow - t0).TotalMilliseconds:0} ms).");
        if (data.Parts.Count == 0) Plugin.L.LogWarning($"Model skin '{skin.Name}': {Path.GetFileName(skin.Model)} has no meshes to show.");
        return data;
    }

    // ------------------------------------------------------------------ a rigged mesh

    private static ModelPart Skinned(GltfScene s, int nodeIndex, GMesh gm, string name, GSkin sk, Func<int, int, double[]> global,
                                     Func<int, int, int> rigOf, double[] toRoot, Rig rig, int[] catOf, Func<int, Material> matOf,
                                     ref double worst, ref string worstBone, List<string> strangers)
    {
        int nj = sk.Joints.Count;
        var jointRig = new int[nj];
        var bindTo = new double[nj][];
        for (int j = 0; j < nj; j++)
        {
            int jn = sk.Joints[j];
            int own = rig.Find(s.Nodes[jn].Name);
            jointRig[j] = own >= 0 ? own : rigOf(jn, 0);
            if (own < 0) strangers.Add(s.Nodes[jn].Name);
            if (jointRig[j] < 0) jointRig[j] = rig.Hips;
            jointRig[j] = rig.BoundBone(jointRig[j]); // weights on a bone none of her meshes hang on go to one they do
            var ibm = sk.InverseBind is not null ? MathD.FromFloats(sk.InverseBind, j * 16) : MathD.Identity();
            var at = MathD.Mul(toRoot, global(jn, 0));
            bindTo[j] = MathD.Mul(at, ibm);
            if (own >= 0 && rig.FromBind[own])
            {
                double d = MathD.Distance(at, rig.Rest[own]);
                if (d > worst)
                {
                    worst = d;
                    worstBone = s.Nodes[jn].Name;
                }
            }
        }
        var nodeAt = MathD.Mul(toRoot, global(nodeIndex, 0));
        int nodeRig = rigOf(nodeIndex, 0);
        int nodeBone = rig.BoundBone(Math.Max(0, nodeRig >= 0 ? nodeRig : rig.Hips));

        var v = new List<Vector3>();
        var n = new List<Vector3>();
        var t = new List<Vector4>();
        var uv = new List<Vector2>();
        var bw = new List<BoneWeight>();
        var vcat = new List<byte>();
        var slots = new Dictionary<int, int>();
        var boneNames = new List<string>();
        var subs = new List<(Material mat, List<int> tris)>();
        bool missingNormals = false, missingTangents = false;
        int Slot(int rigIndex)
        {
            if (!slots.TryGetValue(rigIndex, out int sl))
            {
                sl = boneNames.Count;
                slots[rigIndex] = sl;
                boneNames.Add(rig.Names[rigIndex]);
            }
            return sl;
        }
        var m = new double[16];
        var wsum = new Dictionary<int, float>();
        foreach (var p in gm.Primitives)
        {
            int count = p.VertexCount;
            if (count == 0 || p.Indices is null || p.Indices.Length == 0) continue;
            int start = v.Count;
            bool weighted = p.Joints is not null && p.Weights is not null;
            var normals = p.Normals;
            if (normals is null) missingNormals = true;
            if (p.Tangents is null) missingTangents = true;
            bool flip = false;
            for (int i = 0; i < count; i++)
            {
                // This vertex's bind: its bones' bind matrices, weighted (all the same for a model made in its rest pose).
                Array.Clear(m, 0, 16);
                wsum.Clear();
                float total = 0f;
                if (weighted)
                    for (int k = 0; k < 4; k++)
                    {
                        float wt = p.Weights[i * 4 + k];
                        int j = p.Joints[i * 4 + k];
                        if (wt <= 0f || j < 0 || j >= nj) continue;
                        var b = bindTo[j];
                        for (int e = 0; e < 16; e++) m[e] += wt * b[e];
                        total += wt;
                        int ri = jointRig[j];
                        wsum[ri] = (wsum.TryGetValue(ri, out float o) ? o : 0f) + wt;
                    }
                double[] vb;
                if (total > 1e-6f)
                {
                    for (int e = 0; e < 16; e++) m[e] /= total;
                    vb = m;
                }
                else
                {
                    vb = nodeAt;
                    wsum.Clear();
                    wsum[nodeBone] = 1f;
                    total = 1f;
                }
                if (i == 0) flip = MathD.Det3(vb) < 0;
                var (x, y, z) = MathD.Point(vb, p.Positions[3 * i], p.Positions[3 * i + 1], p.Positions[3 * i + 2]);
                v.Add(new Vector3((float)x, (float)y, (float)z));
                if (normals is not null)
                {
                    var (a, b2, c) = MathD.Norm(MathD.Apply3(MathD.Cofactor3(vb), normals[3 * i], normals[3 * i + 1], normals[3 * i + 2]));
                    n.Add(new Vector3((float)a, (float)b2, (float)c));
                }
                else n.Add(Vector3.up);
                if (p.Tangents is not null)
                {
                    var (a, b2, c) = MathD.Norm(MathD.Vector(vb, p.Tangents[4 * i], p.Tangents[4 * i + 1], p.Tangents[4 * i + 2]));
                    float tw = p.Tangents[4 * i + 3] < 0 ? -1f : 1f;
                    t.Add(new Vector4((float)a, (float)b2, (float)c, MathD.Det3(vb) < 0 ? -tw : tw));
                }
                else t.Add(new Vector4(1f, 0f, 0f, 1f));
                uv.Add(p.Uv0 is not null ? new Vector2(p.Uv0[2 * i], 1f - p.Uv0[2 * i + 1]) : Vector2.zero);

                // Up to four of her bones, strongest first.
                var top = wsum.OrderByDescending(kv => kv.Value).Take(4).ToList();
                float sum = top.Sum(kv => kv.Value);
                var w = new BoneWeight();
                for (int k = 0; k < top.Count; k++)
                {
                    int sl = Slot(top[k].Key);
                    float wt = sum > 0f ? top[k].Value / sum : 0f;
                    switch (k)
                    {
                        case 0: w.m_BoneIndex0 = sl; w.m_Weight0 = wt; break;
                        case 1: w.m_BoneIndex1 = sl; w.m_Weight1 = wt; break;
                        case 2: w.m_BoneIndex2 = sl; w.m_Weight2 = wt; break;
                        default: w.m_BoneIndex3 = sl; w.m_Weight3 = wt; break;
                    }
                }
                bw.Add(w);
                // Its first person piece: the category its bones pull it to most.
                var csum = new float[4];
                foreach (var kv in wsum) csum[kv.Key >= 0 && kv.Key < catOf.Length ? catOf[kv.Key] : FirstPerson.Drop] += kv.Value;
                int best = FirstPerson.Drop;
                for (int c = 1; c < 4; c++)
                    if (csum[c] > csum[best]) best = c;
                vcat.Add((byte)best);
            }
            var mat = matOf(p.Material);
            var sub = subs.FirstOrDefault(x => ReferenceEquals(x.mat, mat)).tris;
            if (sub is null)
            {
                sub = new List<int>();
                subs.Add((mat, sub));
            }
            for (int k = 0; k + 2 < p.Indices.Length; k += 3)
            {
                int a = start + p.Indices[k], b = start + p.Indices[k + 1], c = start + p.Indices[k + 2];
                sub.Add(a);
                if (flip) { sub.Add(c); sub.Add(b); }
                else { sub.Add(b); sub.Add(c); }
            }
        }
        if (v.Count == 0 || boneNames.Count == 0) return null;
        var va = v.ToArray();
        var na = n.ToArray();
        var ta = t.ToArray();
        var uva = uv.ToArray();
        var tris = subs.Select(x => x.tris.ToArray()).ToList();
        if (missingNormals) SmoothNormals(va, tris, na);
        if (missingTangents) Tangents(va, na, uva, tris, ta);
        var bind = new Matrix4x4[boneNames.Count];
        foreach (var kv in slots) bind[kv.Value] = MathD.ToUnity(MathD.Inverse(rig.Rest[kv.Key]));
        var bwa = bw.ToArray();
        var mesh = MakeMesh($"CSC {name}", va, na, ta, uva, bwa, bind, tris);
        var part = new ModelPart
        {
            Name = name, Mesh = mesh, Skinned = true, Bones = boneNames.ToArray(),
            Materials = subs.Select(x => x.mat).ToArray()
        };
        // First person pieces: each triangle with the piece two of its corners belong to.
        var pieceTris = new List<int>[3][];
        var counts = new int[3];
        for (int k = 0; k < 3; k++)
        {
            pieceTris[k] = new List<int>[tris.Count];
            for (int si = 0; si < tris.Count; si++) pieceTris[k][si] = new List<int>();
        }
        for (int si = 0; si < tris.Count; si++)
        {
            var tr = tris[si];
            for (int k = 0; k + 2 < tr.Length; k += 3)
            {
                int a = tr[k], b = tr[k + 1], c = tr[k + 2];
                for (int piece = 0; piece < 3; piece++)
                {
                    int cat = piece + 1; // lower, left arm, right arm
                    int votes = (vcat[a] == cat ? 1 : 0) + (vcat[b] == cat ? 1 : 0) + (vcat[c] == cat ? 1 : 0);
                    if (votes < 2) continue;
                    pieceTris[piece][si].Add(a);
                    pieceTris[piece][si].Add(b);
                    pieceTris[piece][si].Add(c);
                    counts[piece]++;
                    break;
                }
            }
        }
        part.Pieces = new Mesh[3];
        string[] what = { "lower", "left sleeve", "right sleeve" };
        for (int piece = 0; piece < 3; piece++)
            if (counts[piece] > 0)
                part.Pieces[piece] = MakeMesh($"CSC {name} (first person {what[piece]})", va, na, ta, uva, bwa, bind,
                                              pieceTris[piece].Select(x => x.ToArray()).ToList());
        if (part.Pieces.All(x => x is null)) part.Pieces = null;
        return part;
    }

    /// <summary>The joint (index into the skin's joints) carrying the most weight in the mesh, or -1.</summary>
    private static int MainJoint(GMesh gm, int joints)
    {
        if (joints <= 0) return -1;
        var sum = new double[joints];
        foreach (var p in gm.Primitives)
        {
            if (p.Joints is null || p.Weights is null) continue;
            int n = Math.Min(p.Joints.Length, p.Weights.Length);
            for (int i = 0; i < n; i++)
                if (p.Joints[i] >= 0 && p.Joints[i] < joints) sum[p.Joints[i]] += p.Weights[i];
        }
        int best = -1;
        for (int j = 0; j < joints; j++)
            if (sum[j] > 0 && (best < 0 || sum[j] > sum[best])) best = j;
        return best;
    }

    // ------------------------------------------------------------------ a mesh on one bone

    private static ModelPart Rigid(GMesh gm, string name, double[] toBone, Rig rig, int bone, int[] catOf, Func<int, Material> matOf)
    {
        var v = new List<Vector3>();
        var n = new List<Vector3>();
        var t = new List<Vector4>();
        var uv = new List<Vector2>();
        var subs = new List<(Material mat, List<int> tris)>();
        bool flip = MathD.Det3(toBone) < 0, missingNormals = false, missingTangents = false;
        var cof = MathD.Cofactor3(toBone);
        foreach (var p in gm.Primitives)
        {
            int count = p.VertexCount;
            if (count == 0 || p.Indices is null || p.Indices.Length == 0) continue;
            int start = v.Count;
            if (p.Normals is null) missingNormals = true;
            if (p.Tangents is null) missingTangents = true;
            for (int i = 0; i < count; i++)
            {
                var (x, y, z) = MathD.Point(toBone, p.Positions[3 * i], p.Positions[3 * i + 1], p.Positions[3 * i + 2]);
                v.Add(new Vector3((float)x, (float)y, (float)z));
                if (p.Normals is not null)
                {
                    var (a, b, c) = MathD.Norm(MathD.Apply3(cof, p.Normals[3 * i], p.Normals[3 * i + 1], p.Normals[3 * i + 2]));
                    n.Add(new Vector3((float)a, (float)b, (float)c));
                }
                else n.Add(Vector3.up);
                if (p.Tangents is not null)
                {
                    var (a, b, c) = MathD.Norm(MathD.Vector(toBone, p.Tangents[4 * i], p.Tangents[4 * i + 1], p.Tangents[4 * i + 2]));
                    float tw = p.Tangents[4 * i + 3] < 0 ? -1f : 1f;
                    t.Add(new Vector4((float)a, (float)b, (float)c, flip ? -tw : tw));
                }
                else t.Add(new Vector4(1f, 0f, 0f, 1f));
                uv.Add(p.Uv0 is not null ? new Vector2(p.Uv0[2 * i], 1f - p.Uv0[2 * i + 1]) : Vector2.zero);
            }
            var mat = matOf(p.Material);
            var sub = subs.FirstOrDefault(x => ReferenceEquals(x.mat, mat)).tris;
            if (sub is null)
            {
                sub = new List<int>();
                subs.Add((mat, sub));
            }
            for (int k = 0; k + 2 < p.Indices.Length; k += 3)
            {
                int a = start + p.Indices[k], b = start + p.Indices[k + 1], c = start + p.Indices[k + 2];
                sub.Add(a);
                if (flip) { sub.Add(c); sub.Add(b); }
                else { sub.Add(b); sub.Add(c); }
            }
        }
        if (v.Count == 0) return null;
        var va = v.ToArray();
        var na = n.ToArray();
        var ta = t.ToArray();
        var uva = uv.ToArray();
        var tris = subs.Select(x => x.tris.ToArray()).ToList();
        if (missingNormals) SmoothNormals(va, tris, na);
        if (missingTangents) Tangents(va, na, uva, tris, ta);
        return new ModelPart
        {
            Name = name, Mesh = MakeMesh($"CSC {name}", va, na, ta, uva, null, null, tris), Skinned = false,
            Bone = rig.Names[bone], Materials = subs.Select(x => x.mat).ToArray(),
            Lower = bone < catOf.Length && catOf[bone] == FirstPerson.LowerPart
        };
    }

    // ------------------------------------------------------------------ meshes

    private static Mesh MakeMesh(string name, Vector3[] v, Vector3[] n, Vector4[] t, Vector2[] uv, BoneWeight[] bw, Matrix4x4[] bind, List<int[]> tris)
    {
        var mesh = new Mesh { name = name, hideFlags = HideFlags.HideAndDontSave };
        mesh.indexFormat = v.Length > 65000 ? IndexFormat.UInt32 : IndexFormat.UInt16;
        mesh.vertices = v;
        mesh.normals = n;
        mesh.tangents = t;
        mesh.uv = uv;
        if (bw is not null)
        {
            mesh.boneWeights = bw;
            mesh.bindposes = bind;
        }
        mesh.subMeshCount = tris.Count;
        for (int s = 0; s < tris.Count; s++) mesh.SetTriangles(tris[s], s, false, 0);
        var min = new Vector3(float.MaxValue, float.MaxValue, float.MaxValue);
        var max = new Vector3(float.MinValue, float.MinValue, float.MinValue);
        foreach (var p in v)
        {
            min = Vector3.Min(min, p);
            max = Vector3.Max(max, p);
        }
        mesh.bounds = v.Length > 0 ? new Bounds((min + max) * 0.5f, max - min) : new Bounds(Vector3.zero, Vector3.zero);
        return mesh;
    }

    /// <summary>Normals for meshes exported without them: each vertex gets the average of its triangles' normals.</summary>
    private static void SmoothNormals(Vector3[] v, List<int[]> tris, Vector3[] result)
    {
        var acc = new Vector3[v.Length];
        foreach (var tr in tris)
            for (int k = 0; k + 2 < tr.Length; k += 3)
            {
                int a = tr[k], b = tr[k + 1], c = tr[k + 2];
                var f = Vector3.Cross(v[b] - v[a], v[c] - v[a]);
                acc[a] += f;
                acc[b] += f;
                acc[c] += f;
            }
        for (int i = 0; i < v.Length; i++) result[i] = acc[i].sqrMagnitude > 1e-20f ? acc[i].normalized : Vector3.up;
    }

    /// <summary>Tangents from the UVs (per-triangle directions, averaged and made perpendicular to the normal).</summary>
    private static void Tangents(Vector3[] v, Vector3[] nrm, Vector2[] uv, List<int[]> tris, Vector4[] result)
    {
        int n = v.Length;
        var t1 = new Vector3[n];
        var t2 = new Vector3[n];
        foreach (var t in tris)
            for (int k = 0; k + 2 < t.Length; k += 3)
            {
                int a = t[k], b = t[k + 1], c = t[k + 2];
                Vector3 e1 = v[b] - v[a], e2 = v[c] - v[a];
                Vector2 d1 = uv[b] - uv[a], d2 = uv[c] - uv[a];
                float r = d1.x * d2.y - d2.x * d1.y;
                if (Math.Abs(r) < 1e-12f) continue;
                r = 1f / r;
                var sdir = (e1 * d2.y - e2 * d1.y) * r;
                var tdir = (e2 * d1.x - e1 * d2.x) * r;
                t1[a] += sdir; t1[b] += sdir; t1[c] += sdir;
                t2[a] += tdir; t2[b] += tdir; t2[c] += tdir;
            }
        for (int i = 0; i < n; i++)
        {
            var nn = nrm[i];
            var t = t1[i] - nn * Vector3.Dot(nn, t1[i]);
            if (t.sqrMagnitude < 1e-12f)
            {
                t = Vector3.Cross(nn, Math.Abs(nn.y) < 0.9f ? Vector3.up : Vector3.right);
                if (t.sqrMagnitude < 1e-12f) t = Vector3.right;
            }
            t.Normalize();
            float w = Vector3.Dot(Vector3.Cross(nn, t), t2[i]) < 0f ? -1f : 1f;
            result[i] = new Vector4(t.x, t.y, t.z, w);
        }
    }
}
