using System;
using UnityEngine;
using Object = UnityEngine.Object;
using M4 = System.Numerics.Matrix4x4;
using Q = System.Numerics.Quaternion;
using V3 = System.Numerics.Vector3;

namespace MariesWardrobe;

/// <summary>
/// The first person sleeves' own forearm bones: one for each side, shared by every sleeve on it, placed as the sleeve
/// editor (SleeveEditor) sets it for the outfit she wears. In third person you see her sleeves from wherever the camera
/// is; in first person always from her eyes, and the game holds her forearms so that the top of the sleeve (where
/// Balanced's white stripe runs) faces away from them. The sleeve can be turned round her forearm (and moved, tilted,
/// stretched) to show you what third person does.
///
/// The bone is three objects under her forearm bone (so it bends and moves with it exactly): the sleeve's frame (X along
/// her forearm, from the elbow to the wrist), the edit in that frame (place, turn, size), and the frame turned back, which
/// the sleeves are skinned to in place of her forearm. With nothing set it's her forearm, to the last digit.
///
/// Her arm can turn round inside the sleeve too ("arm turn": her upper arm and forearm about their own lengths, her
/// elbow and wrist where they were, her hand put back as the game holds it), so a turned sleeve still has her arm inside
/// it; only her wrist twists, which the cuff hides where it covers it. The sleeve stays where it was set while she does.
/// </summary>
internal static class SleeveTwist
{
    private sealed class Side
    {
        public Transform Upper, Lower, Hand;
        public Transform Frame, Edit, Bone; // the sleeve's frame, the edit in it, the frame turned back (the skin bone)
        public int PosedFrame = -1;
        public Q Upper0, Lower0;            // her arm as the game posed it this frame (world)
        public bool Set;                    // her arm was turned last time
        public Q UpperSet, LowerSet;        // ... to this (world)
        public float Turned;                // how far her arm is turned now (degrees)

        public bool Alive => Util.Alive(Upper) && Util.Alive(Lower) && Util.Alive(Hand) && Util.Alive(Frame) && Util.Alive(Edit) && Util.Alive(Bone);
    }

    private static readonly Side[] Sides = new Side[2];

    /// <summary>
    /// Skins this first person sleeve (side 0 left, 1 right) to its side's own forearm bone instead of hers (made the
    /// first time). False if her arm's bones aren't among the sleeve's.
    /// </summary>
    public static bool Attach(SkinnedMeshRenderer r, Animator anim, int side)
    {
        try
        {
            if (!Util.Alive(r)) return false;
            var s = Ensure(anim, side);
            if (s is null) return false;
            var bones = r.bones;
            if (bones is null) return false;
            for (int i = 0; i < bones.Length; i++)
                if (Util.Alive(bones[i]) && bones[i].Pointer == s.Lower.Pointer)
                {
                    bones[i] = s.Bone;
                    r.bones = bones;
                    return true;
                }
            return false;
        }
        catch (Exception e)
        {
            Util.Warn("sleeve-bone", e);
            return false;
        }
    }

    private static Side Ensure(Animator anim, int side)
    {
        if (anim is null) return null;
        var upper = anim.GetBoneTransform(side == 0 ? HumanBodyBones.LeftUpperArm : HumanBodyBones.RightUpperArm);
        var lower = anim.GetBoneTransform(side == 0 ? HumanBodyBones.LeftLowerArm : HumanBodyBones.RightLowerArm);
        var hand = anim.GetBoneTransform(side == 0 ? HumanBodyBones.LeftHand : HumanBodyBones.RightHand);
        if (!Util.Alive(upper) || !Util.Alive(lower) || !Util.Alive(hand)) return null;
        var s = Sides[side];
        if (s is not null && s.Alive && s.Lower.Pointer == lower.Pointer) return s;
        Drop(side);

        // The frame: X along her forearm (to her hand), Y the bone's own axis most square to it, Z = X x Y.
        var h = hand.localPosition;
        var x = new V3(h.x, h.y, h.z);
        if (x.LengthSquared() < 1e-12f) return null;
        x = V3.Normalize(x);
        V3 pick = V3.UnitY;
        foreach (var c in new[] { V3.UnitY, V3.UnitZ, V3.UnitX })
            if (MathF.Abs(V3.Dot(c, x)) < MathF.Abs(V3.Dot(pick, x)) - 1e-4f) pick = c;
        var y = V3.Normalize(pick - x * V3.Dot(pick, x));
        var z = V3.Cross(x, y);
        var f = Q.Normalize(Q.CreateFromRotationMatrix(new M4(x.X, x.Y, x.Z, 0f, y.X, y.Y, y.Z, 0f, z.X, z.Y, z.Z, 0f, 0f, 0f, 0f, 1f)));

        string name = side == 0 ? "left" : "right";
        var frame = Child(lower, $"CSC first person sleeve frame {name}", ToUnity(f));
        var edit = Child(frame, $"CSC first person sleeve edit {name}", ToUnity(Q.Identity));
        var bone = Child(edit, $"CSC first person sleeve forearm {name}", ToUnity(Q.Conjugate(f)));
        s = new Side { Upper = upper, Lower = lower, Hand = hand, Frame = frame, Edit = edit, Bone = bone };
        Sides[side] = s;
        return s;
    }

    private static Transform Child(Transform parent, string name, Quaternion rot)
    {
        var t = new GameObject(name).transform;
        t.SetParent(parent, false);
        t.localPosition = Vec(0f, 0f, 0f);
        t.localRotation = rot;
        t.localScale = Vec(1f, 1f, 1f);
        return t;
    }

    /// <summary>Takes the sleeves' bones away (her skeleton is gone or the pieces are made again).</summary>
    public static void Reset()
    {
        for (int side = 0; side < 2; side++) Drop(side);
    }

    private static void Drop(int side)
    {
        var s = Sides[side];
        Sides[side] = null;
        if (s is null) return;
        if (s.Set && s.Alive) PutBack(s);
        if (Util.Alive(s.Frame)) Object.Destroy(s.Frame.gameObject);
    }

    /// <summary>
    /// Every frame, after the game has posed her: each side's sleeves placed as set for <paramref name="key"/> (the
    /// outfit or model skin she wears), and her arm turned inside them where a sleeve on that side shows.
    /// </summary>
    public static void Apply(string key, bool[] shown)
    {
        int now = Time.frameCount;
        for (int side = 0; side < 2; side++)
        {
            var s = Sides[side];
            if (s is null || !s.Alive) continue;
            Posed(s, now);
            var set = SleeveEditor.Get(key, side);
            float arm = shown[side] ? Math.Clamp(set.ArmTurn, -180f, 180f) : 0f;
            if (MathF.Abs(arm) > 1e-3f) TurnArm(s, arm);
            Place(s, set);
        }
    }

    /// <summary>Her arm as the game posed it this frame (if nothing has since it was turned, it's put back first).</summary>
    private static void Posed(Side s, int now)
    {
        if (s.PosedFrame == now) return;
        s.PosedFrame = now;
        var u = ToQ(s.Upper.rotation);
        var l = ToQ(s.Lower.rotation);
        if (s.Set && Same(u, s.UpperSet) && Same(l, s.LowerSet)) PutBack(s);
        else
        {
            s.Upper0 = u;
            s.Lower0 = l;
        }
        s.Set = false;
        s.Turned = 0f;
    }

    private static void PutBack(Side s)
    {
        var hand = s.Hand.rotation;
        s.Upper.rotation = ToUnity(s.Upper0);
        s.Lower.rotation = ToUnity(s.Lower0);
        s.Hand.rotation = hand;
        s.Set = false;
    }

    /// <summary>Turns her upper arm and forearm about their own lengths (her hand stays as the game holds it).</summary>
    private static void TurnArm(Side s, float deg)
    {
        var shoulder = ToV(s.Upper.position);
        var elbow = ToV(s.Lower.position);
        var wrist = ToV(s.Hand.position);
        var upperAlong = elbow - shoulder;
        var foreAlong = wrist - elbow;
        if (upperAlong.LengthSquared() < 1e-10f || foreAlong.LengthSquared() < 1e-10f) return;
        float a = deg * MathF.PI / 180f;
        var hand = s.Hand.rotation;
        s.Upper.rotation = ToUnity(Q.Normalize(Q.CreateFromAxisAngle(V3.Normalize(upperAlong), a) * s.Upper0));
        s.Lower.rotation = ToUnity(Q.Normalize(Q.CreateFromAxisAngle(V3.Normalize(foreAlong), a) * s.Lower0));
        s.Hand.rotation = hand;
        s.Set = true;
        s.UpperSet = ToQ(s.Upper.rotation);
        s.LowerSet = ToQ(s.Lower.rotation);
        s.Turned = deg;
    }

    /// <summary>The sleeve's place, turn and size in its frame (less her arm's turn, so the sleeve stays where it was set).</summary>
    private static void Place(Side s, SleeveSet set)
    {
        var back = Q.CreateFromAxisAngle(V3.UnitX, -s.Turned * MathF.PI / 180f);
        var p = V3.Transform(new V3(set.Place[0], set.Place[1], set.Place[2]), back) / Scale(s);
        const float R = MathF.PI / 180f;
        var turn = Q.CreateFromAxisAngle(V3.UnitZ, set.Turn[2] * R) * Q.CreateFromAxisAngle(V3.UnitY, set.Turn[1] * R) *
                   Q.CreateFromAxisAngle(V3.UnitX, set.Turn[0] * R);
        s.Edit.localPosition = Vec(p.X, p.Y, p.Z);
        s.Edit.localRotation = ToUnity(Q.Normalize(back * turn));
        s.Edit.localScale = Vec(Math.Clamp(set.Size[0], 0.1f, 5f), Math.Clamp(set.Size[1], 0.1f, 5f), Math.Clamp(set.Size[2], 0.1f, 5f));
    }

    /// <summary>The size of a metre in the sleeve's frame (her bones may be scaled).</summary>
    private static float Scale(Side s)
    {
        try
        {
            var unit = s.Frame.InverseTransformVector(s.Frame.right);
            float m = MathF.Sqrt(unit.x * unit.x + unit.y * unit.y + unit.z * unit.z);
            return m > 1e-6f ? 1f / m : 1f;
        }
        catch { return 1f; }
    }

    // ------------------------------------------------------------------ for the editor

    public static bool Ready(int side) => Sides[side] is { Alive: true };

    /// <summary>How far her arm is turned on this side now (degrees).</summary>
    public static float ArmTurned(int side) => Sides[side] is { Alive: true } s ? s.Turned : 0f;

    /// <summary>A move in the world (metres) as a move in the sleeve's frame (as it would be with her arm unturned).</summary>
    public static V3 ToFrame(int side, V3 world)
    {
        var s = Sides[side];
        if (s is null || !s.Alive) return V3.Zero;
        var frame = ToQ(s.Frame.rotation) * Q.CreateFromAxisAngle(V3.UnitX, -s.Turned * MathF.PI / 180f);
        return V3.Transform(world, Q.Conjugate(Q.Normalize(frame)));
    }

    /// <summary>Her forearm's direction (elbow to wrist) in the world, or zero.</summary>
    public static V3 Along(int side)
    {
        var s = Sides[side];
        if (s is null || !s.Alive) return V3.Zero;
        var d = ToV(s.Hand.position) - ToV(s.Lower.position);
        return d.LengthSquared() > 1e-10f ? V3.Normalize(d) : V3.Zero;
    }

    /// <summary>The middle of her forearm in the world, or zero.</summary>
    public static V3 Middle(int side)
    {
        var s = Sides[side];
        return s is null || !s.Alive ? V3.Zero : (ToV(s.Hand.position) + ToV(s.Lower.position)) * 0.5f;
    }

    // ------------------------------------------------------------------ helpers

    private static bool Same(Q a, Q b) => MathF.Abs(Q.Dot(a, b)) > 0.999999f;
    internal static Q ToQ(Quaternion q) => new(q.x, q.y, q.z, q.w);
    internal static V3 ToV(Vector3 v) => new(v.x, v.y, v.z);
    internal static Quaternion ToUnity(Q q) => new() { x = q.X, y = q.Y, z = q.Z, w = q.W };
    internal static Vector3 Vec(float x, float y, float z) => new() { x = x, y = y, z = z };
}
