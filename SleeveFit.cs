using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Q = System.Numerics.Quaternion;
using V3 = System.Numerics.Vector3;

namespace MariesWardrobe;

/// <summary>
/// First person sleeves that fit over her arm. The outfits' sleeves were made for the third person view, where her arm
/// may touch them or poke a few millimetres through: Balanced's jacket sits off-centre on her arm (up to 3 mm through
/// under the forearm, flush on the front of the upper arm). From a few metres away that can't be seen; in first person,
/// with her arm right in front of the camera, it showed as slivers of her arm on top of the sleeve.
///
/// So each first person sleeve piece is checked once, when it's made, against her own first person arm on that side
/// (the camera's arm part): wherever her arm comes closer to the sleeve than a small margin, the sleeve is pushed out from
/// the arm's bones just that far. The rest of the sleeve stays as it was, and the third person outfit isn't touched.
/// It's done in the bind pose (the meshes' own space), so the fit holds wherever her bones take the arm, with two
/// exceptions. The end of her forearm is skinned to her hand and turns with it, while the sleeve's cuff stays with the
/// forearm: so the sleeve also gets room for her forearm with the hand bent and turned at the wrist (see Poses). And
/// the sleeve turns about her forearm by itself in first person (see SleeveTwist): so it also gets room for her forearm
/// turning inside it, up to TurnDeg each way.
/// </summary>
internal static class SleeveFit
{
    /// <summary>One of her first person arm meshes, the part of it on one arm, in its own mesh space.</summary>
    internal sealed class ArmShape
    {
        public string Name;
        public V3[] Pos;          // every vertex of the mesh
        public int[] Tris;        // the triangles on that arm (three corners each)
        public int[] Bone;        // each vertex's main bone (index into BoneT and Bind)
        public float[] Fore;      // each vertex's weight on her forearm bone (how much of it turns with the forearm)
        public float[] Hand;      // each vertex's weight on her hand and finger bones (how much of it turns with the wrist)
        public IntPtr[] BoneT;    // the mesh renderer's bones
        public double[][] Bind;   // its bind poses
    }

    /// <summary>Her forearm (elbow to wrist) in the outfits' template, in cm: for the log, which gives the push in cm.</summary>
    internal const float ForearmCm = 28.3f;

    /// <summary>
    /// How far her forearm may turn inside a first person sleeve, each way, at most (less where the sleeve can't be pushed
    /// out far enough for it, see Fit): the sleeve turns with her forearm past that.
    /// </summary>
    internal const float TurnDeg = 90f;
    private const float TurnStepDeg = 15f;    // the turns checked for her forearm itself are this far apart

    private const float MarginShare = 0.035f; // the room left between her arm and the sleeve, as a share of her forearm
    private const float ReachShare = 0.4f;    // how far out from the bone her arm is looked for
    private const float MaxPushShare = 0.1f;  // the most a sleeve point is moved out
    private const float DeepShare = 0.6f;     // closer to the bone than this share of her arm's outside: not a sleeve wall
    private const float SampleShare = 0.05f;  // her arm is checked at points this far apart across its faces
    private const float SampleMarginShare = 0.0175f; // the room left there: half, so the sleeve isn't puffed out round her elbow
    private const float BendDeg = 30f;        // how far her hand bends at the wrist (each way), for the room left
    private const float TwistDeg = 90f;       // how far her hand turns about the forearm (each way)
    private const float CoverShare = 0.02f;   // how far past her wrist a cuff must reach to hide it

    /// <summary>
    /// The outfit mesh's vertex positions with the sleeve pushed out where her arm comes too close, or null if nothing
    /// had to move. <paramref name="pos"/>: all vertices (x, y, z each); <paramref name="tris"/>: the sleeve piece's
    /// triangles (per submesh); <paramref name="chain"/>: her upper arm, forearm and hand bone on that side (indices into
    /// the outfit mesh's bones); <paramref name="arms"/>: her first person arm meshes on that side.
    /// <paramref name="most"/>: the farthest push, as a share of her forearm. <paramref name="turnLo"/> to
    /// <paramref name="turnHi"/>: how far her forearm can turn inside the sleeve (degrees about it, elbow to wrist)
    /// without coming through it; both 0 if it can't turn in it or the sleeve couldn't be checked.
    /// </summary>
    public static float[] Fit(float[] pos, List<int>[] tris, IntPtr[] meshBones, double[][] meshBind, int[] chain, List<ArmShape> arms,
                              out int moved, out float most, out float turnLo, out float turnHi)
    {
        var res = Fit(pos, tris, meshBones, meshBind, chain, arms, -TurnDeg, TurnDeg, out moved, out most, out bool fitted, out turnLo, out turnHi);
        if (!fitted || turnLo <= -TurnDeg && turnHi >= TurnDeg) return res;
        // Her forearm can't turn that far in it one way or both (the sleeve would have to be pushed out farther than
        // MaxPushShare): fitted again for only as far as it can, so the sleeve isn't pushed out for turns it won't get.
        float lo = turnLo, hi = turnHi;
        res = Fit(pos, tris, meshBones, meshBind, chain, arms, lo, hi, out moved, out most, out _, out turnLo, out turnHi);
        turnLo = Math.Max(turnLo, lo);
        turnHi = Math.Min(turnHi, hi);
        return res;
    }

    /// <summary>A point of her arm, looked at from the bone: where it's checked against the sleeve.</summary>
    private struct Ray
    {
        public V3 C, D;     // its nearest point on the bone, and the way out from there to it
        public float Dist;  // how far out it is
        public int Seg;     // the bone it's square to (0 upper arm, 1 forearm), or -1 (from a joint)
        public float At;    // where along that bone (0 to 1 between its joints)
        public float Room;  // the room it should have
        public float Turn;  // her forearm's turn it's at (degrees), if her hand is as it is (else NaN)
    }

    /// <summary>The same, fitted for her forearm turning from <paramref name="turnLo"/> to <paramref name="turnHi"/> degrees inside it.</summary>
    private static float[] Fit(float[] pos, List<int>[] tris, IntPtr[] meshBones, double[][] meshBind, int[] chain, List<ArmShape> arms,
                               float turnLo, float turnHi, out int moved, out float most, out bool fitted, out float okLo, out float okHi)
    {
        moved = 0;
        most = 0f;
        fitted = false;
        okLo = okHi = 0f;
        if (pos is null || chain is null || chain.Length != 3 || arms is null || arms.Count == 0) return null;
        foreach (int b in chain)
            if (b < 0 || b >= meshBind.Length || meshBind[b] is null) return null;

        // Her arm's bones in the outfit mesh's space (where its bind poses put them).
        var joint = new V3[3];
        for (int k = 0; k < 3; k++)
        {
            var (x, y, z) = MathD.Point(MathD.Inverse(meshBind[chain[k]]), 0, 0, 0);
            joint[k] = new V3((float)x, (float)y, (float)z);
        }
        float fore = (joint[2] - joint[1]).Length();
        if (fore < 1e-4f) return null;
        float margin = MarginShare * fore, reach = ReachShare * fore, maxPush = MaxPushShare * fore;

        // Her arm in the same space: each vertex through its main bone's bind poses (the same pose for both meshes as a
        // rule, then nothing changes). Only the part inside the sleeve counts (up to the wrist), as it is, turned about the
        // forearm inside the sleeve, and with her hand bent and turned at the wrist: the vertices skinned to her forearm
        // and hand move with them as far as they're weighted to them.
        var boneIndex = new Dictionary<IntPtr, int>();
        for (int i = 0; i < meshBones.Length; i++)
            if (meshBones[i] != IntPtr.Zero) boneIndex.TryAdd(meshBones[i], i);
        var elbow = joint[1];
        var wrist = joint[2];
        var along = (joint[2] - joint[1]) / fore;
        // The ways her forearm (turn) and hand (wrist) are held that the sleeve leaves room for: her forearm turned in
        // fine steps; the part on her hand also with each wrist pose, not turned and turned in coarser steps (the wrist
        // poses turn it too). Each with the turn it's at, where her hand is as it is: how far her forearm can turn in
        // the sleeve is measured on those (not on what doesn't turn: her upper arm is the same at any turn).
        var still = new List<(Q turn, Q wrist, float at)> { (Q.Identity, Q.Identity, float.NaN) };
        var turned = new List<(Q turn, Q wrist, float at)>();
        foreach (var (t, deg) in Turns(along, turnLo, turnHi, TurnStepDeg)) turned.Add((t, Q.Identity, deg));
        var poses = Poses(along); // poses[0]: as it is
        var withHand = new List<(Q turn, Q wrist, float at)>(turned);
        int handPosed = withHand.Count; // from here on: with her hand posed (sampled across faces only when not turned)
        foreach (var (t, deg) in Turns(along, turnLo, turnHi, Math.Max(-turnLo, turnHi) / 2f))
            for (int i = 1; i < poses.Count; i++) withHand.Add((t, poses[i], float.NaN));
        int maxWays = Math.Max(turned.Count, withHand.Count);
        var armTri = new List<(V3 a, V3 b, V3 c)>();
        var armPts = new List<(V3 p, float at)>();
        var armSamples = new List<(V3 p, float at)>();
        foreach (var arm in arms)
        {
            var p = InMesh(arm, boneIndex, meshBind);
            var hand = arm.Hand;
            var foreW = arm.Fore;
            float HandShare(int v) => hand is not null && v < hand.Length ? hand[v] : 0f;
            float ForeShare(int v) => foreW is not null && v < foreW.Length ? foreW[v] : 0f;
            bool OnHand(int v) => HandShare(v) > 1e-4f;
            bool OnFore(int v) => ForeShare(v) > 1e-4f;
            bool Inside(int v) => V3.Dot(p[v] - joint[1], along) < fore;
            // A vertex with her forearm turned (about its length, through the elbow) and her hand posed at the wrist.
            V3 Posed(int v, (Q turn, Q wrist, float at) k)
            {
                float f = ForeShare(v), s = HandShare(v);
                var q = p[v];
                if (f <= 0f && s <= 0f) return q;
                var onFore = V3.Transform(q - elbow, k.turn) + elbow;
                var onHand = V3.Transform(V3.Transform(q - wrist, k.wrist) + wrist - elbow, k.turn) + elbow;
                return q + f * (onFore - q) + s * (onHand - q);
            }
            List<(Q turn, Q wrist, float at)> Ways(int v) => OnHand(v) ? withHand : OnFore(v) ? turned : still;
            var used = new HashSet<int>();
            var ca = new V3[maxWays];
            var cb = new V3[maxWays];
            var cc = new V3[maxWays];
            for (int t = 0; t + 2 < arm.Tris.Length; t += 3)
            {
                int a = arm.Tris[t], b = arm.Tris[t + 1], c = arm.Tris[t + 2];
                if (!Inside(a) || !Inside(b) || !Inside(c)) continue;
                used.Add(a);
                used.Add(b);
                used.Add(c);
                // The face as it is, or as each way of holding her forearm and hand puts it.
                var ways = OnHand(a) || OnHand(b) || OnHand(c) ? withHand : OnFore(a) || OnFore(b) || OnFore(c) ? turned : still;
                int count = ways.Count;
                for (int k = 0; k < count; k++)
                {
                    ca[k] = Posed(a, ways[k]);
                    cb[k] = Posed(b, ways[k]);
                    cc[k] = Posed(c, ways[k]);
                    armTri.Add((ca[k], cb[k], cc[k]));
                }
                // Points across the face, not only its corners: her arm's faces are long (her forearm has no corners
                // between about a third and two thirds of its length), and so are the sleeve's, so a face of hers can
                // come through one of the sleeve's between their corners. On her hand's part: with her hand posed at the
                // wrist or her forearm turned, not both at once (the corners and faces are checked for those).
                float longest = Math.Max((p[a] - p[b]).Length(), Math.Max((p[b] - p[c]).Length(), (p[c] - p[a]).Length()));
                int steps = (int)Math.Ceiling(longest / (SampleShare * fore));
                if (steps < 2) continue;
                for (int i = 0; i <= steps; i++)
                    for (int j = 0; i + j <= steps; j++)
                    {
                        if (i == steps || j == steps || i + j == 0) continue; // a corner: in already
                        float u = (float)i / steps, w = (float)j / steps, z = 1f - u - w;
                        for (int k = 0; k < count; k++)
                            if (ways != withHand || k < handPosed + poses.Count - 1) // the first coarse turn is none
                                armSamples.Add((u * ca[k] + w * cb[k] + z * cc[k], ways[k].at));
                    }
            }
            foreach (int v in used)
                foreach (var k in Ways(v))
                    armPts.Add((Posed(v, k), k.at));
        }
        if (armTri.Count == 0) return null;
        float eps = 0.002f * fore;

        // Her arm's points: each one's ray out from the bone (they don't move, the sleeve does). A ray from between two
        // joints stays square to that bone, so it can only meet sleeve faces across that spot of it (seg, at); one from a
        // joint itself (seg -1) is checked against every face.
        var all = new List<Ray>(armPts.Count + armSamples.Count);
        float sampleMargin = SampleMarginShare * fore;
        for (int i = 0; i < armPts.Count + armSamples.Count; i++)
        {
            bool corner = i < armPts.Count;
            var (q, turnAt) = corner ? armPts[i] : armSamples[i - armPts.Count];
            if (Project(q, joint, out var c, out float d, out int seg, out float t0) && d > 1e-6f)
                all.Add(new Ray { C = c, D = (q - c) / d, Dist = d, Seg = t0 > 0f && t0 < 1f ? seg : -1, At = t0,
                                  Room = corner ? margin : sampleMargin, Turn = turnAt });
        }
        var bone = new[] { joint[1] - joint[0], joint[2] - joint[1] };
        var boneLen2 = new[] { bone[0].LengthSquared(), bone[1].LengthSquared() };

        // The sleeve's points, welded (corners split for UVs or hard edges move together).
        int n = pos.Length / 3;
        var group = new Dictionary<(long, long, long), int>();
        var members = new List<List<int>>();
        var orig = new List<V3>();
        var sleeveTris = new List<int>();
        var groupOf = new Dictionary<int, int>();
        foreach (var sub in tris)
            foreach (int v in sub)
            {
                if (v < 0 || v >= n) continue;
                if (!groupOf.TryGetValue(v, out int g))
                {
                    var q = new V3(pos[v * 3], pos[v * 3 + 1], pos[v * 3 + 2]);
                    var key = ((long)Math.Round(q.X * 1e4), (long)Math.Round(q.Y * 1e4), (long)Math.Round(q.Z * 1e4));
                    if (!group.TryGetValue(key, out g))
                    {
                        g = members.Count;
                        group[key] = g;
                        members.Add(new List<int>());
                        orig.Add(q);
                    }
                    members[g].Add(v);
                    groupOf[v] = g;
                }
                sleeveTris.Add(g);
            }
        int gn = orig.Count;
        if (gn == 0 || sleeveTris.Count < 3) return null;
        fitted = true;
        var centre = new V3[gn];
        var dir = new V3[gn];
        var dist = new float[gn];
        var ok = new bool[gn];
        for (int g = 0; g < gn; g++)
        {
            ok[g] = Project(orig[g], joint, out centre[g], out dist[g]) && dist[g] > 1e-6f;
            if (ok[g]) dir[g] = (orig[g] - centre[g]) / dist[g];
        }

        var push = new float[gn];
        var cur = orig.ToArray();
        void Apply()
        {
            for (int g = 0; g < gn; g++)
                if (ok[g]) cur[g] = centre[g] + dir[g] * (dist[g] + push[g]);
        }
        var at = new float[gn * 2];                   // each sleeve point's place along both bones (0 to 1 between the joints)
        var lo = new float[sleeveTris.Count / 3 * 2]; // each sleeve face's span along both bones
        var hi = new float[sleeveTris.Count / 3 * 2];
        // The faces across each stretch of the bones (a ray square to a bone only meets those across its spot of it).
        const int stretches = 32;
        int faces = sleeveTris.Count / 3;
        var across = new List<int>[2 * stretches];
        for (int i = 0; i < across.Length; i++) across[i] = new List<int>();
        var everyFace = new List<int>(faces);
        for (int f = 0; f < faces; f++) everyFace.Add(f);
        List<int> Across(in Ray r) => r.Seg < 0 ? everyFace : across[r.Seg * stretches + Math.Clamp((int)(r.At * stretches), 0, stretches - 1)];
        void Spans()
        {
            for (int g = 0; g < gn; g++)
                for (int s = 0; s < 2; s++)
                    at[g * 2 + s] = boneLen2[s] > 1e-20f ? V3.Dot(cur[g] - joint[s], bone[s]) / boneLen2[s] : 0f;
            for (int t = 0, f = 0; t + 2 < sleeveTris.Count; t += 3, f++)
                for (int s = 0; s < 2; s++)
                {
                    float x = at[sleeveTris[t] * 2 + s], y = at[sleeveTris[t + 1] * 2 + s], z = at[sleeveTris[t + 2] * 2 + s];
                    lo[f * 2 + s] = Math.Min(x, Math.Min(y, z)) - 1e-4f;
                    hi[f * 2 + s] = Math.Max(x, Math.Max(y, z)) + 1e-4f;
                }
            foreach (var list in across) list.Clear();
            for (int f = 0; f < faces; f++)
                for (int s = 0; s < 2; s++)
                {
                    if (hi[f * 2 + s] < 0f || lo[f * 2 + s] > 1f) continue;
                    int from = Math.Clamp((int)MathF.Floor(lo[f * 2 + s] * stretches), 0, stretches - 1);
                    int to = Math.Clamp((int)MathF.Floor(hi[f * 2 + s] * stretches), 0, stretches - 1);
                    for (int k = from; k <= to; k++) across[s * stretches + k].Add(f);
                }
        }
        // The sleeve face a ray of hers meets first (its first corner in sleeveTris, or -1), how far out, and where on it.
        int First(in Ray r, out float near, out float hu, out float hv)
        {
            near = float.MaxValue;
            hu = hv = 0f;
            int hit = -1;
            foreach (int f in Across(r))
            {
                int t = f * 3;
                if (r.Seg >= 0 && (r.At < lo[f * 2 + r.Seg] || r.At > hi[f * 2 + r.Seg])) continue;
                if (Hit(r.C, r.D, cur[sleeveTris[t]], cur[sleeveTris[t + 1]], cur[sleeveTris[t + 2]], out float s, out float u, out float v) && s < near)
                {
                    near = s;
                    hit = t;
                    hu = u;
                    hv = v;
                }
            }
            return hit;
        }
        // Only a wall round her arm counts: not a cap or cuff edge (facing along the arm), nor a piece that crosses deep
        // inside her arm (Maid's inner frills).
        bool Wall(int hit, in Ray r, float near)
        {
            var ta = cur[sleeveTris[hit]];
            var tn = V3.Cross(cur[sleeveTris[hit + 1]] - ta, cur[sleeveTris[hit + 2]] - ta);
            float tl = tn.Length();
            return tl >= 1e-12f && Math.Abs(V3.Dot(tn / tl, r.D)) >= 0.3f && near >= DeepShare * r.Dist;
        }

        // The passes and the check below look at every point on its own: spread over the processor's cores (it's done
        // once per outfit, on her first look at it in first person, and turning her forearm made it some times the work).
        var add = new float[gn];
        var gate = new object();
        var rays = all;
        for (int pass = 0; pass < 6; pass++)
        {
            int changed = 0;
            // Each sleeve point: out past her arm's outside in its direction from the bone, plus the margin.
            Parallel.For(0, gn, g =>
            {
                if (!ok[g]) return;
                float far = -1f;
                foreach (var (a, b, c) in armTri)
                    if (Hit(centre[g], dir[g], a, b, c, out float t) && t < reach && t > far) far = t;
                // A point well inside her arm belongs to a cap or a piece across it, not to a wall round it: left alone.
                if (far < 0f || dist[g] < DeepShare * far) return;
                float need = Math.Min(far + margin - dist[g], maxPush);
                if (need > push[g] + eps)
                {
                    push[g] = need;
                    Interlocked.Increment(ref changed);
                }
            });
            Apply();
            // Each point of her arm: inside the sleeve with the margin to spare (her arm between the sleeve's points).
            // The sleeve only ever moves out, so a point that missed it or had room to spare keeps it: checked no more.
            Array.Clear(add, 0, gn);
            Spans();
            var keep = new bool[rays.Count];
            var now = rays;
            Parallel.For(0, now.Count, () => new float[gn], (i, _, mine) =>
            {
                var ray = now[i];
                int hitTri = First(ray, out float near, out float hu, out float hv);
                if (hitTri < 0 || near >= ray.Dist + 2f * ray.Room) return mine;
                keep[i] = true;
                if (near >= ray.Dist + ray.Room - eps || !Wall(hitTri, ray, near)) return mine;
                // The face moves out there by moving its corners, each by its share of that spot (the least movement
                // that does it): a corner far from where her arm comes through stays nearly where it was.
                float deficit = ray.Dist + ray.Room - near;
                float b0 = 1f - hu - hv, sum2 = b0 * b0 + hu * hu + hv * hv;
                for (int k = 0; k < 3; k++)
                {
                    int g = sleeveTris[hitTri + k];
                    float part = deficit * (k == 0 ? b0 : k == 1 ? hu : hv) / Math.Max(sum2, 1e-6f);
                    if (ok[g] && part > mine[g]) mine[g] = part;
                }
                return mine;
            }, mine =>
            {
                lock (gate)
                    for (int g = 0; g < gn; g++)
                        if (mine[g] > add[g]) add[g] = mine[g];
            });
            var tight = new List<Ray>();
            for (int i = 0; i < now.Count; i++)
                if (keep[i]) tight.Add(now[i]);
            rays = tight;
            for (int g = 0; g < gn; g++)
                if (add[g] > 0f && push[g] < maxPush)
                {
                    push[g] = Math.Min(push[g] + add[g], maxPush);
                    changed++;
                }
            Apply();
            if (changed == 0) break;
        }

        // How far her forearm can turn inside the sleeve as it is now, each way: up to the first turn at which a point of
        // her arm's outside (her hand as it is) shows, through every layer of the sleeve there (Maid's frills and
        // Balanced's inner sleeve end inside its cuff are covered by the layer outside them). None if one shows as she is.
        // Her arm's outside at each spot along the bones is its farthest point there: points well inside that (on faces
        // across her arm) don't show.
        const int bins = 16;
        var outside = new float[2 * bins + 1]; // the last: at the elbow (rays from the joint)
        int Bin(in Ray r) => r.Seg < 0 ? 2 * bins : r.Seg * bins + Math.Clamp((int)(r.At * bins), 0, bins - 1);
        foreach (var ray in all)
            if (ray.Dist > outside[Bin(ray)]) outside[Bin(ray)] = ray.Dist;
        outside[2 * bins] = Math.Max(outside[2 * bins], Math.Max(outside[bins - 1], outside[bins]));
        Spans();
        var shows = new bool[all.Count];
        Parallel.For(0, all.Count, i =>
        {
            var ray = all[i];
            if (float.IsNaN(ray.Turn) || ray.Dist < DeepShare * outside[Bin(ray)]) return;
            float farthest = -1f;
            foreach (int f in Across(ray))
            {
                int t = f * 3;
                if (ray.Seg >= 0 && (ray.At < lo[f * 2 + ray.Seg] || ray.At > hi[f * 2 + ray.Seg])) continue;
                if (Hit(ray.C, ray.D, cur[sleeveTris[t]], cur[sleeveTris[t + 1]], cur[sleeveTris[t + 2]], out float s) && s > farthest &&
                    Wall(t, ray, float.MaxValue))
                    farthest = s;
            }
            shows[i] = farthest >= 0f && farthest < ray.Dist - eps;
        });
        var seen = new SortedSet<float>();
        var through = new HashSet<float>();
        for (int i = 0; i < all.Count; i++)
        {
            if (float.IsNaN(all[i].Turn)) continue;
            seen.Add(all[i].Turn);
            if (shows[i]) through.Add(all[i].Turn);
        }
        if (!through.Contains(0f))
        {
            foreach (float a in seen)
                if (a > 0f)
                {
                    if (through.Contains(a)) break;
                    okHi = a;
                }
            foreach (float a in seen.Reverse())
                if (a < 0f)
                {
                    if (through.Contains(a)) break;
                    okLo = a;
                }
        }

        float[] res = null;
        for (int g = 0; g < gn; g++)
        {
            if (!ok[g] || push[g] <= 1e-4f * fore) continue;
            res ??= (float[])pos.Clone();
            moved++;
            most = Math.Max(most, push[g] / fore);
            foreach (int v in members[g])
            {
                res[v * 3] = cur[g].X;
                res[v * 3 + 1] = cur[g].Y;
                res[v * 3 + 2] = cur[g].Z;
            }
        }
        return res;
    }

    /// <summary>
    /// The ways her hand is held that the sleeve leaves room for, as turns about the wrist: as it is, bent four ways and
    /// in between, turned both ways about the forearm (half and full), and turned and bent at once.
    /// <paramref name="along"/>: her forearm's direction.
    /// </summary>
    private static List<Q> Poses(V3 along)
    {
        var up = Math.Abs(along.Y) < 0.9f ? V3.UnitY : V3.UnitZ;
        var p1 = V3.Normalize(V3.Cross(along, up));
        var p2 = V3.Cross(along, p1);
        float bend = BendDeg * MathF.PI / 180f, twist = TwistDeg * MathF.PI / 180f;
        var res = new List<Q> { Q.Identity };
        foreach (var axis in new[] { p1, p2, V3.Normalize(p1 + p2), V3.Normalize(p1 - p2) })
        {
            res.Add(Q.CreateFromAxisAngle(axis, -bend));
            res.Add(Q.CreateFromAxisAngle(axis, bend));
        }
        foreach (float s in new[] { -1f, -0.5f, 0.5f, 1f }) res.Add(Q.CreateFromAxisAngle(along, s * twist));
        foreach (float s in new[] { -1f, 1f })
            foreach (var axis in new[] { p1, p2 })
                foreach (float b in new[] { -1f, 1f })
                    res.Add(Q.Concatenate(Q.CreateFromAxisAngle(along, s * twist), Q.CreateFromAxisAngle(axis, b * bend)));
        return res;
    }

    /// <summary>
    /// Turns about her forearm (<paramref name="along"/>) from none to <paramref name="lo"/> and to <paramref name="hi"/>
    /// degrees, at most <paramref name="stepDeg"/> apart, each with its angle: none first.
    /// </summary>
    /// <summary>Her arm mesh's vertices in the outfit mesh's space: each through its main bone's bind poses in both.</summary>
    private static V3[] InMesh(ArmShape arm, Dictionary<IntPtr, int> boneIndex, double[][] meshBind)
    {
        var toMesh = new Dictionary<int, double[]>();
        var p = new V3[arm.Pos.Length];
        for (int v = 0; v < p.Length; v++)
        {
            int b = arm.Bone[v];
            if (!toMesh.TryGetValue(b, out var m))
            {
                m = null;
                if (b >= 0 && b < arm.BoneT.Length && b < arm.Bind.Length && arm.Bind[b] is not null &&
                    boneIndex.TryGetValue(arm.BoneT[b], out int mb) && meshBind[mb] is not null)
                    m = MathD.Mul(MathD.Inverse(meshBind[mb]), arm.Bind[b]);
                toMesh[b] = m;
            }
            if (m is null) p[v] = arm.Pos[v];
            else
            {
                var (x, y, z) = MathD.Point(m, arm.Pos[v].X, arm.Pos[v].Y, arm.Pos[v].Z);
                p[v] = new V3((float)x, (float)y, (float)z);
            }
        }
        return p;
    }

    /// <summary>
    /// Whether the sleeve piece reaches past her wrist: past where her first person arm on that side is skinned to both
    /// her forearm and her hand (that twists when her forearm is turned and her hand isn't), so its cuff hides that.
    /// The arguments as for Fit.
    /// </summary>
    public static bool CoversWrist(float[] pos, List<int>[] tris, IntPtr[] meshBones, double[][] meshBind, int[] chain, List<ArmShape> arms)
    {
        if (pos is null || tris is null || chain is null || chain.Length != 3 || arms is null || arms.Count == 0) return false;
        foreach (int b in chain)
            if (b < 0 || b >= meshBind.Length || meshBind[b] is null) return false;
        V3 Joint(int k)
        {
            var (x, y, z) = MathD.Point(MathD.Inverse(meshBind[chain[k]]), 0, 0, 0);
            return new V3((float)x, (float)y, (float)z);
        }
        var elbow = Joint(1);
        var wrist = Joint(2);
        float fore = (wrist - elbow).Length();
        if (fore < 1e-4f) return false;
        var along = (wrist - elbow) / fore;
        float sleeveEnd = float.NegativeInfinity, blendEnd = float.NegativeInfinity;
        foreach (var sub in tris)
            foreach (int v in sub)
                if (v >= 0 && v * 3 + 2 < pos.Length)
                    sleeveEnd = Math.Max(sleeveEnd, V3.Dot(new V3(pos[v * 3], pos[v * 3 + 1], pos[v * 3 + 2]) - elbow, along) / fore);
        var boneIndex = new Dictionary<IntPtr, int>();
        for (int i = 0; i < meshBones.Length; i++)
            if (meshBones[i] != IntPtr.Zero) boneIndex.TryAdd(meshBones[i], i);
        foreach (var arm in arms)
        {
            if (arm.Hand is null || arm.Fore is null) continue;
            V3[] p = null;
            foreach (int v in arm.Tris)
            {
                if (v < 0 || v >= arm.Pos.Length || v >= arm.Hand.Length || v >= arm.Fore.Length || arm.Hand[v] <= 1e-4f || arm.Fore[v] <= 1e-4f) continue;
                p ??= InMesh(arm, boneIndex, meshBind);
                blendEnd = Math.Max(blendEnd, V3.Dot(p[v] - elbow, along) / fore);
            }
        }
        return !float.IsNegativeInfinity(blendEnd) && sleeveEnd >= blendEnd + CoverShare;
    }

    private static List<(Q q, float deg)> Turns(V3 along, float lo, float hi, float stepDeg)
    {
        var res = new List<(Q, float)> { (Q.Identity, 0f) };
        if (stepDeg <= 0f) return res;
        foreach (float end in new[] { lo, hi })
        {
            if (Math.Abs(end) < 1e-3f) continue;
            int n = Math.Max(1, (int)Math.Ceiling(Math.Abs(end) / stepDeg - 1e-3f));
            for (int i = 1; i <= n; i++)
            {
                float deg = end * i / n;
                res.Add((Q.CreateFromAxisAngle(along, deg * MathF.PI / 180f), deg));
            }
        }
        return res;
    }

    /// <summary>
    /// The nearest point on her arm's bones (shoulder to elbow, elbow to wrist) and how far away it is; false past the
    /// shoulder or the wrist (no "out" there).
    /// </summary>
    private static bool Project(V3 p, V3[] joint, out V3 centre, out float dist) => Project(p, joint, out centre, out dist, out _, out _);

    /// <summary>The same, with the bone (0 upper arm, 1 forearm) and where along it (0 to 1 between its joints).</summary>
    private static bool Project(V3 p, V3[] joint, out V3 centre, out float dist, out int seg, out float along)
    {
        centre = default;
        dist = float.MaxValue;
        seg = -1;
        along = 0f;
        bool ok = false;
        for (int s = 0; s < 2; s++)
        {
            var a = joint[s];
            var ab = joint[s + 1] - a;
            float len2 = ab.LengthSquared();
            if (len2 < 1e-20f) continue;
            float t = V3.Dot(p - a, ab) / len2;
            var c = a + ab * Math.Clamp(t, 0f, 1f);
            float d = (p - c).Length();
            if (d >= dist) continue;
            dist = d;
            centre = c;
            seg = s;
            along = t;
            ok = !(s == 0 && t < 0f) && !(s == 1 && t > 1f);
        }
        return ok;
    }

    /// <summary>Where a ray from <paramref name="o"/> along <paramref name="d"/> meets a triangle (Möller-Trumbore).</summary>
    private static bool Hit(V3 o, V3 d, V3 a, V3 b, V3 c, out float t) => Hit(o, d, a, b, c, out t, out _, out _);

    /// <summary>The same, with where on the triangle: <paramref name="u"/> toward b, <paramref name="v"/> toward c.</summary>
    private static bool Hit(V3 o, V3 d, V3 a, V3 b, V3 c, out float t, out float u, out float v)
    {
        t = 0f;
        u = v = 0f;
        var e1 = b - a;
        var e2 = c - a;
        var h = V3.Cross(d, e2);
        float det = V3.Dot(e1, h);
        if (Math.Abs(det) < 1e-14f) return false;
        float f = 1f / det;
        var s = o - a;
        u = f * V3.Dot(s, h);
        if (u < 0f || u > 1f) return false;
        var q = V3.Cross(s, e1);
        v = f * V3.Dot(d, q);
        if (v < 0f || u + v > 1f) return false;
        t = f * V3.Dot(e2, q);
        return t > 1e-6f;
    }
}
