using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using MariesWardrobe.Gltf;
using UnityEngine;
using UnityEngine.Rendering;

namespace MariesWardrobe;

/// <summary>
/// The model template, written with the skin templates ([Modding] ExportTemplates): Templates\Marie.gltf (and its
/// Marie.bin) to open in Blender - her skeleton in its rest pose and every mesh of hers (body, head, every outfit)
/// rigged to it, textured with the colour templates next to it - and Templates\_parts.txt, the names of her parts
/// (what a model skin's "hide =" takes) and of her bones.
///
/// Everything is in the space of her mesh root's parent (upright, metres), turned into glTF's (X mirrored). The bones
/// keep their place and turn but not their scale (Blender bones can't have one); every mesh is written where it sits
/// in the rest pose, and each bone's inverse bind matrix is just the inverse of where that bone sits. The meshes are
/// read back from the graphics card (they're "unreadable"), like the first person pieces.
/// </summary>
internal static class ModelTemplate
{
    private enum State { Idle, Waiting, Reading }

    private static State _state = State.Idle;
    private static playerSkins _ps;
    private static Rig _rig;
    private static int _waited;

    public static bool Running => _state != State.Idle;
    public static string File => Path.Combine(Skins.TemplatesDir, "Marie.gltf");

    public static void Begin(playerSkins ps)
    {
        _ps = ps;
        _rig = Rig.Of(ps);
        if (_rig is null || _rig.Bones.Count == 0)
        {
            Plugin.L.LogWarning("Model template: Marie's skeleton wasn't found; Marie.gltf isn't written.");
            return;
        }
        if (!D3D11Reader.Supported)
        {
            Plugin.L.LogWarning("Model template: needs Direct3D 11 (to read her meshes back); Marie.gltf isn't written.");
            return;
        }
        _waited = 0;
        _state = State.Waiting;
    }

    public static void Tick()
    {
        switch (_state)
        {
            case State.Waiting:
                if (D3D11Reader.Busy)
                {
                    if (++_waited > 1200)
                    {
                        Plugin.L.LogWarning("Model template: the mesh reader stayed busy; Marie.gltf isn't written.");
                        _state = State.Idle;
                    }
                    return;
                }
                var buffers = new List<IntPtr>();
                foreach (var r in _rig.Renderers)
                {
                    var mesh = MeshOf(r);
                    if (Util.Alive(mesh)) buffers.AddRange(FirstPerson.Buffers(mesh));
                }
                D3D11Reader.Request(buffers.Distinct());
                _state = State.Reading;
                return;
            case State.Reading:
                if (!D3D11Reader.Done) return;
                try { Write(); }
                catch (Exception e) { Util.Warn("model-template", e); }
                D3D11Reader.Clear();
                _state = State.Idle;
                return;
        }
    }

    private static Mesh MeshOf(Renderer r)
    {
        if (!Util.Alive(r)) return null;
        var smr = r.TryCast<SkinnedMeshRenderer>();
        if (smr is not null) return smr.sharedMesh;
        var mf = r.GetComponent<MeshFilter>();
        return Util.Alive(mf) ? mf.sharedMesh : null;
    }

    // ------------------------------------------------------------------ writing

    private static void Write()
    {
        var t0 = DateTime.UtcNow;
        var rig = _rig;
        var ps = _ps;
        var w = new GltfWriter();
        int nb = rig.Bones.Count;

        // The bones: where each sits in the rest pose (export space, glTF axes), without scale.
        var at = new double[nb][];
        for (int i = 0; i < nb; i++)
        {
            var (t, r, _) = MathD.Decompose(MathD.Mirror(MathD.Mul(rig.ToExport, rig.Rest[i])));
            at[i] = MathD.Trs(t, r, new[] { 1f, 1f, 1f });
        }
        var nodeOf = new int[nb];
        for (int i = 0; i < nb; i++)
        {
            int p = rig.Parents[i];
            var local = p >= 0 ? MathD.Mul(MathD.Inverse(at[p]), at[i]) : at[i];
            var (t, r, s) = MathD.Decompose(local);
            nodeOf[i] = w.AddNode(rig.Names[i], p >= 0 ? nodeOf[p] : -1, t, r, s);
        }
        var ibm = new float[nb * 16];
        for (int i = 0; i < nb; i++)
        {
            var inv = MathD.Inverse(at[i]);
            for (int k = 0; k < 16; k++) ibm[i * 16 + k] = (float)inv[k];
        }
        int skin = w.AddSkin("Marie", nodeOf, ibm);

        // Her meshes, each where it sits in the rest pose, rigged (parts that aren't skinned hang on their bone).
        var materials = new Dictionary<IntPtr, int>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        var skipped = new List<string>();
        int meshes = 0, verts = 0;
        foreach (var r in rig.Renderers)
        {
            try
            {
                var mesh = MeshOf(r);
                if (!Util.Alive(mesh)) continue;
                if (AddMesh(w, rig, ps, r, mesh, skin, materials, names, out string why, out int n)) { meshes++; verts += n; }
                else skipped.Add($"{r.name} ({why})");
            }
            catch (Exception e) { skipped.Add($"{r.name} ({e.GetType().Name}: {e.Message})"); }
        }
        Directory.CreateDirectory(Skins.TemplatesDir);
        w.SaveGltf(File);
        WriteParts(ps, rig);
        Plugin.L.LogInfo($"Model template written: {File} - {nb} bones, {meshes} meshes ({verts} vertices), {materials.Count} materials " +
                         $"({(DateTime.UtcNow - t0).TotalMilliseconds:0} ms; rig: {rig.Note})" +
                         (skipped.Count > 0 ? $"; left out: {string.Join(", ", skipped)}" : "") + ". Open it in Blender: File > Import > glTF 2.0.");
    }

    private static bool AddMesh(GltfWriter w, Rig rig, playerSkins ps, Renderer r, Mesh mesh, int skin, Dictionary<IntPtr, int> materials,
                                HashSet<string> names, out string why, out int n)
    {
        n = 0;
        var data = FirstPerson.Streams(mesh, out var strides, out why);
        if (data is null) return false;
        n = mesh.vertexCount;
        var pos = FirstPerson.Attribute(mesh, data, strides, VertexAttribute.Position, out int pd);
        if (pos is null || pd < 3)
        {
            why = "positions unreadable";
            return false;
        }
        float[] nrm = null, uv = null;
        int nd = 0, ud = 0;
        if (mesh.HasVertexAttribute(VertexAttribute.Normal)) nrm = FirstPerson.Attribute(mesh, data, strides, VertexAttribute.Normal, out nd);
        if (mesh.HasVertexAttribute(VertexAttribute.TexCoord0)) uv = FirstPerson.Attribute(mesh, data, strides, VertexAttribute.TexCoord0, out ud);

        // Per vertex: the matrix from the mesh into export space, and its bones (rig indices) and weights.
        var smr = r.TryCast<SkinnedMeshRenderer>();
        var joints = new int[n * 4];
        var weights = new float[n * 4];
        var toExport = new double[n][];
        if (smr is not null && mesh.HasVertexAttribute(VertexAttribute.BlendIndices))
        {
            var bones = smr.bones;
            var bind = mesh.bindposes;
            int nbones = bones?.Length ?? 0, nbind = bind?.Length ?? 0;
            var rigOf = new int[nbones];
            var a = new double[nbones][];
            var meshToRoot = MathD.Mul(MathD.FromUnity(rig.Root.worldToLocalMatrix), MathD.FromUnity(smr.transform.localToWorldMatrix));
            int rootRig = Util.Alive(smr.rootBone) && rig.Index.TryGetValue(smr.rootBone.Pointer, out int rr) ? rr : Math.Max(0, rig.Hips);
            for (int b = 0; b < nbones; b++)
            {
                rigOf[b] = Util.Alive(bones[b]) && rig.Index.TryGetValue(bones[b].Pointer, out int ri) ? ri : -1;
                a[b] = rigOf[b] >= 0 && b < nbind
                    ? MathD.Mul(rig.ToExport, rig.Rest[rigOf[b]], MathD.FromUnity(bind[b]))
                    : MathD.Mul(rig.ToExport, meshToRoot);
            }
            var idx = FirstPerson.Attribute(mesh, data, strides, VertexAttribute.BlendIndices, out int idim);
            float[] wgt = null;
            int wdim = 0;
            if (mesh.HasVertexAttribute(VertexAttribute.BlendWeight)) wgt = FirstPerson.Attribute(mesh, data, strides, VertexAttribute.BlendWeight, out wdim);
            var fallback = MathD.Mul(rig.ToExport, meshToRoot);
            for (int v = 0; v < n; v++)
            {
                float best = -1f, sum = 0f;
                int bestBone = -1, k4 = 0;
                for (int k = 0; k < idim && idx is not null; k++)
                {
                    int b = (int)idx[v * idim + k];
                    float wt = wgt is null ? (k == 0 ? 1f : 0f) : k < wdim ? wgt[v * wdim + k] : 0f;
                    if (wt <= 0f || b < 0 || b >= nbones || rigOf[b] < 0) continue;
                    if (wt > best)
                    {
                        best = wt;
                        bestBone = b;
                    }
                    if (k4 < 4)
                    {
                        joints[v * 4 + k4] = rigOf[b];
                        weights[v * 4 + k4] = wt;
                        k4++;
                        sum += wt;
                    }
                }
                if (sum > 0f)
                    for (int k = 0; k < 4; k++) weights[v * 4 + k] /= sum;
                else
                {
                    joints[v * 4] = rootRig;
                    weights[v * 4] = 1f;
                }
                toExport[v] = bestBone >= 0 ? a[bestBone] : fallback;
            }
        }
        else
        {
            // Not skinned: where it hangs, rigged wholly to the bone above it.
            var m = MathD.Mul(rig.ToExport, rig.RestOf(r.transform, out int bone));
            for (int v = 0; v < n; v++)
            {
                toExport[v] = m;
                joints[v * 4] = Math.Max(0, bone);
                weights[v * 4] = 1f;
            }
            if (bone < 0) joints = null;
        }

        // glTF: X mirrored, V flipped, triangles the other way round.
        var p = new float[n * 3];
        var nn = nrm is not null && nd >= 3 ? new float[n * 3] : null;
        var tc = uv is not null && ud >= 2 ? new float[n * 2] : null;
        double[] lastM = null, lastC = null;
        for (int v = 0; v < n; v++)
        {
            var m = toExport[v];
            var (x, y, z) = MathD.Point(m, pos[v * pd], pos[v * pd + 1], pos[v * pd + 2]);
            p[v * 3] = (float)-x;
            p[v * 3 + 1] = (float)y;
            p[v * 3 + 2] = (float)z;
            if (nn is not null)
            {
                if (!ReferenceEquals(m, lastM))
                {
                    lastM = m;
                    lastC = MathD.Cofactor3(m);
                }
                var (a, b, c) = MathD.Norm(MathD.Apply3(lastC, nrm[v * nd], nrm[v * nd + 1], nrm[v * nd + 2]));
                nn[v * 3] = (float)-a;
                nn[v * 3 + 1] = (float)b;
                nn[v * 3 + 2] = (float)c;
            }
            if (tc is not null)
            {
                tc[v * 2] = uv[v * ud];
                tc[v * 2 + 1] = 1f - uv[v * ud + 1];
            }
        }

        var ib = D3D11Reader.Get(mesh.GetNativeIndexBufferPtr());
        if (ib is null)
        {
            why = "triangles unreadable";
            return false;
        }
        bool wide = mesh.indexFormat == IndexFormat.UInt32;
        int isz = wide ? 4 : 2;
        var mats = Skins.Original(r);
        string name = Unique(r.name, names);
        int gm = w.AddMesh(name);
        int subs = mesh.subMeshCount, tris = 0;
        for (int s = 0; s < subs; s++)
        {
            if (mesh.GetTopology(s) != MeshTopology.Triangles) continue;
            int start = (int)mesh.GetIndexStart(s), count = (int)mesh.GetIndexCount(s), bv = (int)mesh.GetBaseVertex(s);
            if ((start + count) * isz > ib.Length) continue;
            var list = new List<int>(count);
            for (int t = 0; t + 2 < count; t += 3)
            {
                int a = FirstPerson.Index(ib, start + t, wide) + bv, b = FirstPerson.Index(ib, start + t + 1, wide) + bv, c = FirstPerson.Index(ib, start + t + 2, wide) + bv;
                if (a >= n || b >= n || c >= n) continue;
                list.Add(a);
                list.Add(c);
                list.Add(b);
            }
            if (list.Count == 0) continue;
            tris += list.Count / 3;
            var mat = mats is not null && mats.Length > 0 ? mats[Math.Min(s, mats.Length - 1)] : null;
            int gmat = Util.Alive(mat) ? MaterialOf(w, ps, rig, r, mat, materials) : -1;
            // Each part only with the vertices its triangles use (Blender would keep the others as loose points).
            var remap = new Dictionary<int, int>();
            var used = new List<int>();
            var idx = new int[list.Count];
            for (int k = 0; k < list.Count; k++)
            {
                if (!remap.TryGetValue(list[k], out int ni))
                {
                    ni = used.Count;
                    remap[list[k]] = ni;
                    used.Add(list[k]);
                }
                idx[k] = ni;
            }
            int u = used.Count;
            var sp = new float[u * 3];
            var sn = nn is not null ? new float[u * 3] : null;
            var st = tc is not null ? new float[u * 2] : null;
            var sj = joints is not null ? new int[u * 4] : null;
            var sw = joints is not null ? new float[u * 4] : null;
            for (int k = 0; k < u; k++)
            {
                int o = used[k];
                Array.Copy(p, o * 3, sp, k * 3, 3);
                if (sn is not null) Array.Copy(nn, o * 3, sn, k * 3, 3);
                if (st is not null) Array.Copy(tc, o * 2, st, k * 2, 2);
                if (sj is not null)
                {
                    Array.Copy(joints, o * 4, sj, k * 4, 4);
                    Array.Copy(weights, o * 4, sw, k * 4, 4);
                }
            }
            w.AddPrimitive(gm, sp, sn, st, idx, gmat, sj, sw);
        }
        if (tris == 0)
        {
            why = "no triangles";
            return false;
        }
        int node = w.AddNode(name, -1);
        w.SetMesh(node, gm);
        if (joints is not null) w.SetSkin(node, skin);
        return true;
    }

    private static string Unique(string name, HashSet<string> names)
    {
        string n = string.IsNullOrEmpty(name) ? "mesh" : name, u = n;
        for (int k = 2; !names.Add(u); k++) u = $"{n}~{k}";
        return u;
    }

    /// <summary>A glTF material for one of hers: its colour texture is the matching picture of the skin templates.</summary>
    private static int MaterialOf(GltfWriter w, playerSkins ps, Rig rig, Renderer r, Material m, Dictionary<IntPtr, int> done)
    {
        if (done.TryGetValue(m.Pointer, out int known)) return known;
        int tex = -1;
        Texture col = null;
        foreach (var prop in new[] { "_BaseColorMap", "_MainTex", "_BaseMap" })
        {
            try
            {
                if (!m.HasProperty(prop)) continue;
                var t = m.GetTexture(prop);
                if (!Util.Alive(t)) continue;
                col = t;
                break;
            }
            catch { }
        }
        if (col is not null)
        {
            // The outfit this part belongs to first, then the others (her own textures are in every outfit's folder).
            int n = Outfits.Count(ps);
            var order = new List<int>();
            if (rig.OutfitOf.TryGetValue(r.Pointer, out string outfit)) order.Add(Outfits.IndexOf(ps, outfit));
            for (int k = 0; k < n; k++)
                if (!order.Contains(k)) order.Add(k);
            foreach (int k in order)
            {
                if (k < 0) continue;
                var scope = Skins.ScopeOf(ps, k);
                if (!scope.Keys.TryGetValue(col.Pointer, out string key)) continue;
                string folder = Util.SafeFileName(Outfits.NameOf(ps, k));
                if (!System.IO.File.Exists(Path.Combine(Skins.TemplatesDir, folder, key + ".png"))) continue;
                tex = w.AddTextureUri($"{Uri.EscapeDataString(folder)}/{Uri.EscapeDataString(key)}.png");
                break;
            }
        }
        bool cut = false, blend = false, twoSided = false;
        float cutoff = 0.5f;
        try
        {
            cut = (m.HasProperty("_AlphaCutoffEnable") && m.GetFloat("_AlphaCutoffEnable") > 0.5f) || m.IsKeywordEnabled("_ALPHATEST_ON");
            // See-through (her eyes, lashes and pupils): BLEND, so Blender shows them as they look in game.
            blend = m.IsKeywordEnabled("_SURFACE_TYPE_TRANSPARENT") || (m.HasProperty("_SurfaceType") && m.GetFloat("_SurfaceType") > 0.5f) ||
                    m.GetTag("RenderType", false) == "Transparent";
            if (m.HasProperty("_AlphaCutoff")) cutoff = m.GetFloat("_AlphaCutoff");
            twoSided = (m.HasProperty("_DoubleSidedEnable") && m.GetFloat("_DoubleSidedEnable") > 0.5f) ||
                       (m.HasProperty("_CullMode") && m.GetFloat("_CullMode") < 0.5f);
        }
        catch { }
        int i = w.AddMaterial(string.IsNullOrEmpty(m.name) ? "material" : m.name, null, tex, 0f, 0.7f, twoSided, blend ? "BLEND" : cut ? "MASK" : null, cutoff);
        done[m.Pointer] = i;
        return i;
    }

    // ------------------------------------------------------------------ the names

    private static void WriteParts(playerSkins ps, Rig rig)
    {
        var sb = new StringBuilder();
        sb.Append("Marie's Wardrobe - Marie's parts and bones\r\n");
        sb.Append("================================================\r\n");
        sb.Append("\r\n");
        sb.Append("Her parts. A model skin's \"hide =\" line takes these names (an outfit's\r\n");
        sb.Append("models are hidden while the skin is worn).\r\n");
        sb.Append("\r\n");
        int n = Outfits.Count(ps);
        var modelNames = new List<(string outfit, string model)>();
        for (int k = 0; k < n; k++)
        {
            try
            {
                var m = ps.playModelList[k];
                foreach (var arr in new[] { m.thirdPersonModels, m.firstPersonModels })
                    if (arr is not null)
                        for (int j = 0; j < arr.Length; j++)
                            if (Util.Alive(arr[j]) && !string.IsNullOrEmpty(arr[j].name)) modelNames.Add((Outfits.NameOf(ps, k), arr[j].name));
            }
            catch { }
        }
        var own = new List<string>();
        var byOutfit = new Dictionary<string, List<string>>();
        var extras = new List<string>();
        foreach (var r in rig.Renderers)
        {
            if (!Util.Alive(r)) continue;
            if (rig.OutfitOf.TryGetValue(r.Pointer, out string outfit))
            {
                if (!byOutfit.TryGetValue(outfit, out var l)) byOutfit[outfit] = l = new List<string>();
                if (!l.Contains(r.name)) l.Add(r.name);
                continue;
            }
            var with = modelNames.Where(x => r.name.Contains(x.model) && r.name != x.model).Select(x => x.outfit).Distinct().ToList();
            if (with.Count > 0) extras.Add($"{r.name} (comes on with {string.Join(", ", with)})");
            else if (!own.Contains(r.name)) own.Add(r.name);
        }
        Wrap(sb, "Her own (every outfit)", own);
        for (int k = 0; k < n; k++)
        {
            string o = Outfits.NameOf(ps, k);
            if (byOutfit.TryGetValue(o, out var l)) Wrap(sb, o, l);
        }
        if (extras.Count > 0) Wrap(sb, "Turned on by name with an outfit", extras);
        sb.Append("\r\n");
        sb.Append("Her bones (rig a model to these names; don't rename them):\r\n");
        sb.Append("\r\n");
        for (int i = 0; i < rig.Bones.Count; i++)
        {
            int depth = 0;
            for (int p = rig.Parents[i]; p >= 0 && depth < 40; p = rig.Parents[p]) depth++;
            sb.Append(new string(' ', 2 + Math.Min(depth, 30))).Append(rig.Names[i]).Append("\r\n");
        }
        System.IO.File.WriteAllText(Path.Combine(Skins.TemplatesDir, "_parts.txt"), Ascii(sb.ToString()), Encoding.ASCII);
    }

    private static void Wrap(StringBuilder sb, string title, List<string> items)
    {
        sb.Append(title).Append(":\r\n");
        var line = new StringBuilder("  ");
        for (int i = 0; i < items.Count; i++)
        {
            string item = items[i] + (i < items.Count - 1 ? "," : "");
            if (line.Length > 2 && line.Length + 1 + item.Length > 76)
            {
                sb.Append(line).Append("\r\n");
                line.Clear().Append("  ");
            }
            if (line.Length > 2) line.Append(' ');
            line.Append(item);
        }
        if (line.Length > 2) sb.Append(line).Append("\r\n");
        sb.Append("\r\n");
    }

    private static string Ascii(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (char c in s) sb.Append(c < 128 ? c : '?');
        return sb.ToString();
    }
}
