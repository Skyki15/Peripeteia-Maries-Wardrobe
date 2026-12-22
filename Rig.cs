using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace MariesWardrobe;

/// <summary>
/// Marie's skeleton as the model template and the model skins see it: her bones (every bone her skinned meshes hang
/// on, and the transforms above them up to her mesh root), with names made unique, and their REST pose - the pose her
/// meshes were bound in - in the mesh root's space, taken from those meshes' bind poses (bones without one: from the
/// pose they're in, which for the containers above her hips is their rest pose anyway).
///
/// The template is written in the space of her mesh root's parent (upright, in metres): <see cref="ToExport"/>.
/// </summary>
internal sealed class Rig
{
    public Transform Root;
    public readonly List<Transform> Bones = new();                           // parents before children
    public readonly List<string> Names = new();                              // unique names, same order
    public readonly List<int> Parents = new();                               // index of the parent bone, or -1
    public readonly Dictionary<string, int> ByName = new(StringComparer.Ordinal);
    public readonly Dictionary<IntPtr, int> Index = new();
    public double[][] Rest;                                                  // bone -> mesh root space
    public bool[] FromBind;
    public Transform RootBone;                                               // her skinned meshes' root bone
    public int Layer;
    public uint RenderingLayerMask;
    public double[] ToExport, FromExport;                                    // mesh root <-> its parent
    public readonly List<Renderer> Renderers = new();                        // hers: body, head, outfits
    public readonly Dictionary<IntPtr, string> OutfitOf = new();             // renderer -> outfit name, or absent (her own)
    public int Hips = -1;
    public string Note;

    private static Rig _cached;

    /// <summary>Her rig on the current player (made once per player).</summary>
    public static Rig Of(playerSkins ps)
    {
        var root = ps is null ? null : Outfits.MeshRoot(ps);
        if (root is null) return null;
        if (_cached is not null && Util.Alive(_cached.Root) && _cached.Root.Pointer == root.Pointer && _cached.Bones.All(Util.Alive)) return _cached;
        _cached = Make(ps, root);
        return _cached;
    }

    /// <summary>The bone a name stands for: the unique name, or (Blender's ".001" copies) without that suffix.</summary>
    public int Find(string name)
    {
        if (string.IsNullOrEmpty(name)) return -1;
        if (ByName.TryGetValue(name, out int i)) return i;
        var m = System.Text.RegularExpressions.Regex.Match(name, @"^(.*)\.\d{3}$");
        if (m.Success && ByName.TryGetValue(m.Groups[1].Value, out i)) return i;
        foreach (var kv in ByName)
            if (string.Equals(kv.Key, name, StringComparison.OrdinalIgnoreCase)) return kv.Value;
        return -1;
    }

    /// <summary>Her renderers: what hangs right under the mesh root (its own renderer), under her head, and the outfits' models.</summary>
    public static List<Renderer> Hers(playerSkins ps, Transform root, Dictionary<IntPtr, string> outfitOf = null)
    {
        var list = new List<Renderer>();
        var seen = new HashSet<IntPtr>();
        void Add(Renderer r, string outfit)
        {
            if (!Util.Alive(r) || r.name.StartsWith("CSC ", StringComparison.Ordinal) ||
                r.name.EndsWith(FarArms.CopySuffix, StringComparison.Ordinal) || !seen.Add(r.Pointer)) return;
            list.Add(r);
            if (outfit is not null && outfitOf is not null) outfitOf[r.Pointer] = outfit;
        }
        var models = new HashSet<IntPtr>();
        int n = Outfits.Count(ps);
        var outfitModels = new List<(string name, GameObject go)>();
        for (int k = 0; k < n; k++)
        {
            try
            {
                var m = ps.playModelList[k];
                foreach (var arr in new[] { m.thirdPersonModels, m.firstPersonModels })
                    if (arr is not null)
                        for (int j = 0; j < arr.Length; j++)
                            if (Util.Alive(arr[j]))
                            {
                                models.Add(arr[j].transform.Pointer);
                                outfitModels.Add((Outfits.NameOf(ps, k), arr[j]));
                            }
            }
            catch { }
        }
        // Her own body first (the bind poses of her own meshes are the rest pose), then her head, then the outfits.
        for (int c = 0; c < root.childCount; c++)
        {
            var t = root.GetChild(c);
            if (!models.Contains(t.Pointer)) Add(t.GetComponent<Renderer>(), null);
        }
        var head = Util.FindDeep(root, "Marie_Head");
        if (head is not null)
            foreach (var r in head.GetComponentsInChildren<Renderer>(true))
                if (!models.Contains(r.transform.Pointer)) Add(r, null);
        foreach (var (name, go) in outfitModels)
            foreach (var r in go.GetComponentsInChildren<Renderer>(true)) Add(r, name);
        return list;
    }

    private static Rig Make(playerSkins ps, Transform root)
    {
        var rig = new Rig { Root = root };
        rig.Renderers.AddRange(Hers(ps, root, rig.OutfitOf));
        var smrs = rig.Renderers.Select(r => r.TryCast<SkinnedMeshRenderer>()).Where(s => s is not null && Util.Alive(s.sharedMesh)).ToList();

        // Every bone they use, and what's above them up to the mesh root.
        var set = new HashSet<IntPtr>();
        foreach (var s in smrs)
        {
            var bones = s.bones;
            if (bones is null) continue;
            for (int i = 0; i < bones.Length; i++)
                for (var t = bones[i]; Util.Alive(t) && t.Pointer != root.Pointer && Util.IsUnder(t, root); t = t.parent)
                    if (!set.Add(t.Pointer)) break;
        }
        // In the hierarchy's own order (parents first, children in order), names made unique in that order.
        void Walk(Transform t, int parent, int depth)
        {
            if (depth > 200) return;
            for (int c = 0; c < t.childCount; c++)
            {
                var ch = t.GetChild(c);
                int me = parent;
                if (set.Contains(ch.Pointer))
                {
                    me = rig.Bones.Count;
                    rig.Bones.Add(ch);
                    rig.Parents.Add(parent);
                    string name = string.IsNullOrEmpty(ch.name) ? "bone" : ch.name, unique = name;
                    for (int k = 2; rig.ByName.ContainsKey(unique); k++) unique = $"{name}~{k}";
                    rig.Names.Add(unique);
                    rig.ByName[unique] = me;
                    rig.Index[ch.Pointer] = me;
                }
                Walk(ch, me, depth + 1);
            }
        }
        Walk(root, -1, 0);

        // Rest pose from the bind poses (her own meshes first), the rest from the transforms.
        int nb = rig.Bones.Count;
        rig.Rest = new double[nb][];
        rig.FromBind = new bool[nb];
        var rootInv = MathD.FromUnity(root.worldToLocalMatrix);
        double worst = 0;
        string worstBone = null;
        foreach (var s in smrs)
        {
            Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppStructArray<Matrix4x4> bind;
            try { bind = s.sharedMesh.bindposes; }
            catch { continue; }
            var bones = s.bones;
            if (bind is null || bones is null) continue;
            var meshToRoot = MathD.Mul(rootInv, MathD.FromUnity(s.transform.localToWorldMatrix));
            for (int i = 0; i < bones.Length && i < bind.Length; i++)
            {
                var b = bones[i];
                if (!Util.Alive(b) || !rig.Index.TryGetValue(b.Pointer, out int bi)) continue;
                var w = MathD.Mul(meshToRoot, MathD.Inverse(MathD.FromUnity(bind[i])));
                if (rig.Rest[bi] is null)
                {
                    rig.Rest[bi] = w;
                    rig.FromBind[bi] = true;
                }
                else
                {
                    double d = MathD.Distance(rig.Rest[bi], w);
                    if (d > worst)
                    {
                        worst = d;
                        worstBone = $"{rig.Names[bi]} in {s.name}";
                    }
                }
            }
            if (rig.RootBone is null && Util.Alive(s.rootBone))
            {
                rig.RootBone = s.rootBone;
                rig.Layer = s.gameObject.layer;
                rig.RenderingLayerMask = s.renderingLayerMask;
            }
        }
        // Bones no mesh is bound to: under a known bone, where they sit on it; above the known bones (her hips, which
        // the animation moves), where the first known bone under them is - not where the animation has them now.
        // (Nothing of hers hangs on them; a model's weights on them go to a bound bone, see BoundBone.)
        var headT = HeadTransform();
        int fromPose = 0;
        var unbound = new List<string>();
        for (int i = 0; i < nb; i++)
        {
            if (rig.Rest[i] is not null) continue;
            fromPose++;
            unbound.Add(rig.Names[i]);
            int p = rig.Parents[i];
            if (p >= 0 && rig.Rest[p] is not null)
            {
                rig.Rest[i] = MathD.Mul(rig.Rest[p], RestLocal(rig.Bones[i], headT));
                continue;
            }
            int below = -1;
            for (int k = i + 1; k < nb && below < 0; k++)
                if (rig.FromBind[k] && rig.IsBelow(k, i)) below = k;
            rig.Rest[i] = below >= 0 ? (double[])rig.Rest[below].Clone() : MathD.Mul(rootInv, MathD.FromUnity(rig.Bones[i].localToWorldMatrix));
        }
        rig.ToExport = ExportSpace(rig, root, out string space);
        rig.FromExport = MathD.Inverse(rig.ToExport);
        var anim = Outfits.PlayerAnimator();
        try
        {
            var hips = anim is not null && anim.isHuman ? anim.GetBoneTransform(HumanBodyBones.Hips) : null;
            if (Util.Alive(hips) && rig.Index.TryGetValue(hips.Pointer, out int hi)) rig.Hips = hi;
        }
        catch { }
        if (rig.Hips < 0 && Util.Alive(rig.RootBone) && rig.Index.TryGetValue(rig.RootBone.Pointer, out int ri)) rig.Hips = ri;
        if (rig.Hips < 0 && nb > 0) rig.Hips = 0;
        rig.Note = $"{nb} bones ({nb - fromPose} from bind poses{(unbound.Count > 0 ? $"; not bound: {string.Join(", ", unbound)}" : "")}), " +
                   $"{smrs.Count} skinned meshes, {rig.Renderers.Count - smrs.Count} other meshes; template space: {space}" +
                   (worstBone is not null && worst > 0.001 ? $"; bind poses differ by up to {worst * 100:0.#} cm ({worstBone})" : "");
        Plugin.L.LogInfo($"Marie's rig: {rig.Note}.");
        return rig;
    }

    /// <summary>Whether bone <paramref name="k"/> hangs (somewhere) under bone <paramref name="i"/>.</summary>
    public bool IsBelow(int k, int i)
    {
        for (int p = Parents[k], n = 0; p >= 0 && n < 256; p = Parents[p], n++)
            if (p == i) return true;
        return false;
    }

    /// <summary>
    /// The bone a model's weights on bone <paramref name="i"/> go to: itself if her meshes are bound to it, else the
    /// nearest such bone above it, else her meshes' root bone (her hips' container is moved by the animation, and
    /// none of her own meshes hang on it).
    /// </summary>
    public int BoundBone(int i)
    {
        for (int b = i, n = 0; b >= 0 && n < 256; b = Parents[b], n++)
            if (FromBind[b]) return b;
        if (Util.Alive(RootBone) && Index.TryGetValue(RootBone.Pointer, out int r) && FromBind[r]) return r;
        for (int b = 0; b < FromBind.Length; b++)
            if (FromBind[b]) return b;
        return Math.Max(0, i);
    }

    /// <summary>
    /// The template's space, the same every time: her mesh root turned and scaled as under its parent (to the
    /// nearest quarter turn: upright, in metres), moved so her feet are at height 0 and her root bone at the middle.
    /// Only her rest pose decides it, not where the mesh root or her bones happen to be now.
    /// </summary>
    private static double[] ExportSpace(Rig rig, Transform root, out string note)
    {
        var q = root.localRotation;
        var s = root.localScale;
        var turn = Snap(MathD.Local(Vector3.zero, q, Vector3.one));
        double sx = Round(s.x), sy = Round(s.y), sz = Round(s.z);
        var m = MathD.Mul(turn, MathD.Trs(0, 0, 0, 0, 0, 0, 1, sx, sy, sz));
        double minY = double.MaxValue, cx = 0, cz = 0;
        for (int i = 0; i < rig.Bones.Count; i++)
        {
            if (!rig.FromBind[i]) continue;
            var (_, y, _) = MathD.Point(m, rig.Rest[i][12], rig.Rest[i][13], rig.Rest[i][14]);
            if (y < minY) minY = y;
        }
        if (minY == double.MaxValue) minY = 0;
        int center = Util.Alive(rig.RootBone) && rig.Index.TryGetValue(rig.RootBone.Pointer, out int r) ? r : rig.Bones.Count > 0 ? 0 : -1;
        if (center >= 0)
        {
            var (x, _, z) = MathD.Point(m, rig.Rest[center][12], rig.Rest[center][13], rig.Rest[center][14]);
            cx = x;
            cz = z;
        }
        note = $"mesh root turned ({q.x:0.###}, {q.y:0.###}, {q.z:0.###}, {q.w:0.###}), scale ({sx:G4}, {sy:G4}, {sz:G4}), at ({root.localPosition.x:0.###}, " +
               $"{root.localPosition.y:0.###}, {root.localPosition.z:0.###}); feet at {minY:0.###} -> 0";
        return MathD.Mul(MathD.Trs(-cx, -minY, -cz, 0, 0, 0, 1, 1, 1, 1), m);
    }

    /// <summary>A rotation matrix moved to the nearest quarter turns (if it is that close to one).</summary>
    private static double[] Snap(double[] r)
    {
        var o = (double[])r.Clone();
        for (int col = 0; col < 3; col++)
            for (int row = 0; row < 3; row++)
            {
                double v = r[col * 4 + row];
                o[col * 4 + row] = Math.Abs(v) > 0.9 ? Math.Sign(v) : Math.Abs(v) < 0.1 ? 0 : double.NaN;
            }
        for (int i = 0; i < 16; i++)
            if (double.IsNaN(o[i])) return r;
        return Math.Abs(Math.Abs(MathD.Det3(o)) - 1) < 1e-9 ? o : r;
    }

    private static double Round(double v) => v == 0 ? 0 : double.Parse(v.ToString("G4", System.Globalization.CultureInfo.InvariantCulture), System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>The head PlayerMovement pushes forward in first person (so the camera doesn't see inside it).</summary>
    internal static Transform HeadTransform()
    {
        try
        {
            var hub = GameObjects.Instance;
            var pm = Util.Alive(hub) ? hub.playerMovement : null;
            var mh = Util.Alive(pm) ? pm.mariesHead : null;
            return Util.Alive(mh) ? mh : null;
        }
        catch { return null; }
    }

    /// <summary>
    /// A transform's local matrix in her rest pose: as it is, except her head in its third person place and her pupils
    /// looking straight ahead (the game's Eyeballs moves them from their ZeroPosition to where she looks).
    /// </summary>
    internal static double[] RestLocal(Transform t, Transform head)
    {
        if (head is not null && t.Pointer == head.Pointer)
        {
            var p = Outfits.HeadThirdPerson ?? Outfits.HeadThirdPersonDefault;
            return MathD.Local(p, t.localRotation, t.localScale);
        }
        if (PupilRest(t) is Vector3 zero) return MathD.Local(zero, t.localRotation, t.localScale);
        return MathD.Local(t);
    }

    private static readonly Dictionary<IntPtr, Vector3> Pupils = new();
    private static int _pupilsFrame = -1;

    /// <summary>The pupil's place looking straight ahead, if the game's Eyeballs moves this transform.</summary>
    internal static Vector3? PupilRest(Transform t)
    {
        if (!Util.Alive(t)) return null;
        int frame = Time.frameCount;
        if (frame != _pupilsFrame)
        {
            _pupilsFrame = frame;
            Pupils.Clear();
            try
            {
                foreach (var e in UnityEngine.Object.FindObjectsOfType<Eyeballs>())
                {
                    if (!Util.Alive(e)) continue;
                    var zero = e.ZeroPosition;
                    if (Util.Alive(e.leftPupil)) Pupils[e.leftPupil.Pointer] = zero;
                    if (Util.Alive(e.rightPupil)) Pupils[e.rightPupil.Pointer] = zero;
                }
            }
            catch { }
        }
        return Pupils.TryGetValue(t.Pointer, out var z) ? z : null;
    }

    /// <summary>
    /// Where a transform under her mesh root sits in the rest pose (mesh root space): from the nearest bone above it
    /// (or the transform itself), down through the transforms in between as they are (her head in its third person
    /// place). Also tells which bone that is (-1: none).
    /// </summary>
    public double[] RestOf(Transform t, out int bone)
    {
        bone = -1;
        var head = HeadTransform();
        var chain = new List<Transform>();
        var cur = t;
        for (int i = 0; i < 256 && Util.Alive(cur) && cur.Pointer != Root.Pointer; i++, cur = cur.parent)
        {
            if (Index.TryGetValue(cur.Pointer, out int bi))
            {
                bone = bi;
                break;
            }
            chain.Add(cur);
        }
        var m = bone >= 0 ? Rest[bone] : MathD.Identity();
        for (int i = chain.Count - 1; i >= 0; i--) m = MathD.Mul(m, RestLocal(chain[i], head));
        return m;
    }
}
