using System;
using UnityEngine;

namespace MariesWardrobe;

/// <summary>
/// 4x4 matrices in doubles, column-major (glTF's order: [column * 4 + row]), for the model template and model skins:
/// precise, and independent of what Unity's own math was left in this game build.
/// </summary>
internal static class MathD
{
    public static double[] Identity() => new double[] { 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1 };

    /// <summary>Translation, rotation (x, y, z, w) and scale, as one matrix.</summary>
    public static double[] Trs(double tx, double ty, double tz, double qx, double qy, double qz, double qw, double sx, double sy, double sz)
    {
        double len = Math.Sqrt(qx * qx + qy * qy + qz * qz + qw * qw);
        if (len < 1e-12) { qx = 0; qy = 0; qz = 0; qw = 1; }
        else { qx /= len; qy /= len; qz /= len; qw /= len; }
        double r00 = 1 - 2 * (qy * qy + qz * qz), r01 = 2 * (qx * qy - qz * qw), r02 = 2 * (qx * qz + qy * qw);
        double r10 = 2 * (qx * qy + qz * qw), r11 = 1 - 2 * (qx * qx + qz * qz), r12 = 2 * (qy * qz - qx * qw);
        double r20 = 2 * (qx * qz - qy * qw), r21 = 2 * (qy * qz + qx * qw), r22 = 1 - 2 * (qx * qx + qy * qy);
        return new[]
        {
            r00 * sx, r10 * sx, r20 * sx, 0,
            r01 * sy, r11 * sy, r21 * sy, 0,
            r02 * sz, r12 * sz, r22 * sz, 0,
            tx, ty, tz, 1
        };
    }

    public static double[] Trs(float[] t, float[] q, float[] s) => Trs(t[0], t[1], t[2], q[0], q[1], q[2], q[3], s[0], s[1], s[2]);

    /// <summary>A transform's local matrix (position, rotation, scale under its parent).</summary>
    public static double[] Local(Transform t) => Local(t.localPosition, t.localRotation, t.localScale);

    public static double[] Local(Vector3 p, Quaternion q, Vector3 s) => Trs(p.x, p.y, p.z, q.x, q.y, q.z, q.w, s.x, s.y, s.z);

    public static double[] Mul(double[] a, double[] b)
    {
        var c = new double[16];
        for (int col = 0; col < 4; col++)
            for (int row = 0; row < 4; row++)
            {
                double v = 0;
                for (int k = 0; k < 4; k++) v += a[k * 4 + row] * b[col * 4 + k];
                c[col * 4 + row] = v;
            }
        return c;
    }

    public static double[] Mul(double[] a, double[] b, double[] c) => Mul(Mul(a, b), c);

    public static (double, double, double) Point(double[] m, double x, double y, double z) =>
        (m[0] * x + m[4] * y + m[8] * z + m[12], m[1] * x + m[5] * y + m[9] * z + m[13], m[2] * x + m[6] * y + m[10] * z + m[14]);

    public static (double, double, double) Vector(double[] m, double x, double y, double z) =>
        (m[0] * x + m[4] * y + m[8] * z, m[1] * x + m[5] * y + m[9] * z, m[2] * x + m[6] * y + m[10] * z);

    public static double Det3(double[] m) =>
        m[0] * (m[5] * m[10] - m[9] * m[6]) - m[4] * (m[1] * m[10] - m[9] * m[2]) + m[8] * (m[1] * m[6] - m[5] * m[2]);

    /// <summary>The 3x3 part's cofactor matrix (rows: [r*3+c]), proportional to the inverse transpose: carries normals.</summary>
    public static double[] Cofactor3(double[] m)
    {
        double a00 = m[0], a01 = m[4], a02 = m[8];
        double a10 = m[1], a11 = m[5], a12 = m[9];
        double a20 = m[2], a21 = m[6], a22 = m[10];
        double sign = Det3(m) < 0 ? -1 : 1;
        return new[]
        {
            sign * (a11 * a22 - a12 * a21), -sign * (a10 * a22 - a12 * a20), sign * (a10 * a21 - a11 * a20),
            -sign * (a01 * a22 - a02 * a21), sign * (a00 * a22 - a02 * a20), -sign * (a00 * a21 - a01 * a20),
            sign * (a01 * a12 - a02 * a11), -sign * (a00 * a12 - a02 * a10), sign * (a00 * a11 - a01 * a10)
        };
    }

    public static (double, double, double) Apply3(double[] c, double x, double y, double z) =>
        (c[0] * x + c[1] * y + c[2] * z, c[3] * x + c[4] * y + c[5] * z, c[6] * x + c[7] * y + c[8] * z);

    public static (double, double, double) Norm((double x, double y, double z) v)
    {
        double l = Math.Sqrt(v.x * v.x + v.y * v.y + v.z * v.z);
        return l < 1e-20 ? (0, 1, 0) : (v.x / l, v.y / l, v.z / l);
    }

    /// <summary>The inverse of an affine matrix (identity if it can't be inverted).</summary>
    public static double[] Inverse(double[] m)
    {
        double det = Det3(m);
        if (Math.Abs(det) < 1e-30) return Identity();
        double inv = 1.0 / det;
        // The 3x3 part's inverse = adjugate / det; in column-major [col*4+row].
        double a00 = m[0], a01 = m[4], a02 = m[8];
        double a10 = m[1], a11 = m[5], a12 = m[9];
        double a20 = m[2], a21 = m[6], a22 = m[10];
        var r = new double[16];
        r[0] = (a11 * a22 - a12 * a21) * inv;
        r[4] = -(a01 * a22 - a02 * a21) * inv;
        r[8] = (a01 * a12 - a02 * a11) * inv;
        r[1] = -(a10 * a22 - a12 * a20) * inv;
        r[5] = (a00 * a22 - a02 * a20) * inv;
        r[9] = -(a00 * a12 - a02 * a10) * inv;
        r[2] = (a10 * a21 - a11 * a20) * inv;
        r[6] = -(a00 * a21 - a01 * a20) * inv;
        r[10] = (a00 * a11 - a01 * a10) * inv;
        double tx = m[12], ty = m[13], tz = m[14];
        r[12] = -(r[0] * tx + r[4] * ty + r[8] * tz);
        r[13] = -(r[1] * tx + r[5] * ty + r[9] * tz);
        r[14] = -(r[2] * tx + r[6] * ty + r[10] * tz);
        r[15] = 1;
        return r;
    }

    /// <summary>
    /// The same transform seen through a mirror in X: glTF (right-handed) and Unity (left-handed) differ by that
    /// mirror, and converting a matrix either way is S * m * S with S = diag(-1, 1, 1, 1).
    /// </summary>
    public static double[] Mirror(double[] m)
    {
        var r = (double[])m.Clone();
        for (int col = 0; col < 4; col++)
            for (int row = 0; row < 4; row++)
                if ((col == 0) != (row == 0)) r[col * 4 + row] = -r[col * 4 + row];
        return r;
    }

    public static double[] FromUnity(Matrix4x4 u) => new double[]
    {
        u.m00, u.m10, u.m20, u.m30,
        u.m01, u.m11, u.m21, u.m31,
        u.m02, u.m12, u.m22, u.m32,
        u.m03, u.m13, u.m23, u.m33
    };

    public static Matrix4x4 ToUnity(double[] d)
    {
        var u = new Matrix4x4();
        u.m00 = (float)d[0]; u.m10 = (float)d[1]; u.m20 = (float)d[2]; u.m30 = (float)d[3];
        u.m01 = (float)d[4]; u.m11 = (float)d[5]; u.m21 = (float)d[6]; u.m31 = (float)d[7];
        u.m02 = (float)d[8]; u.m12 = (float)d[9]; u.m22 = (float)d[10]; u.m32 = (float)d[11];
        u.m03 = (float)d[12]; u.m13 = (float)d[13]; u.m23 = (float)d[14]; u.m33 = (float)d[15];
        return u;
    }

    public static float[] ToFloats(double[] d)
    {
        var f = new float[16];
        for (int i = 0; i < 16; i++) f[i] = (float)d[i];
        return f;
    }

    public static double[] FromFloats(float[] f, int offset)
    {
        var d = new double[16];
        for (int i = 0; i < 16; i++) d[i] = f[offset + i];
        return d;
    }

    public static double Distance(double[] a, double[] b)
    {
        double dx = a[12] - b[12], dy = a[13] - b[13], dz = a[14] - b[14];
        return Math.Sqrt(dx * dx + dy * dy + dz * dz);
    }

    /// <summary>Translation, rotation (x, y, z, w) and scale of an affine matrix (column-major).</summary>
    public static (float[] t, float[] r, float[] s) Decompose(double[] m)
    {
        var t = new[] { (float)m[12], (float)m[13], (float)m[14] };
        double c0x = m[0], c0y = m[1], c0z = m[2];
        double c1x = m[4], c1y = m[5], c1z = m[6];
        double c2x = m[8], c2y = m[9], c2z = m[10];
        double sx = Math.Sqrt(c0x * c0x + c0y * c0y + c0z * c0z);
        double sy = Math.Sqrt(c1x * c1x + c1y * c1y + c1z * c1z);
        double sz = Math.Sqrt(c2x * c2x + c2y * c2y + c2z * c2z);
        if (Det3(m) < 0) sx = -sx;
        var s = new[] { (float)sx, (float)sy, (float)sz };
        if (Math.Abs(sx) < 1e-12 || sy < 1e-12 || sz < 1e-12) return (t, new[] { 0f, 0f, 0f, 1f }, s);
        double r00 = c0x / sx, r10 = c0y / sx, r20 = c0z / sx;
        double r01 = c1x / sy, r11 = c1y / sy, r21 = c1z / sy;
        double r02 = c2x / sz, r12 = c2y / sz, r22 = c2z / sz;
        double qw, qx, qy, qz;
        double tr = r00 + r11 + r22;
        if (tr > 0)
        {
            double S = Math.Sqrt(tr + 1.0) * 2;
            qw = 0.25 * S; qx = (r21 - r12) / S; qy = (r02 - r20) / S; qz = (r10 - r01) / S;
        }
        else if (r00 > r11 && r00 > r22)
        {
            double S = Math.Sqrt(1.0 + r00 - r11 - r22) * 2;
            qw = (r21 - r12) / S; qx = 0.25 * S; qy = (r01 + r10) / S; qz = (r02 + r20) / S;
        }
        else if (r11 > r22)
        {
            double S = Math.Sqrt(1.0 + r11 - r00 - r22) * 2;
            qw = (r02 - r20) / S; qx = (r01 + r10) / S; qy = 0.25 * S; qz = (r12 + r21) / S;
        }
        else
        {
            double S = Math.Sqrt(1.0 + r22 - r00 - r11) * 2;
            qw = (r10 - r01) / S; qx = (r02 + r20) / S; qy = (r12 + r21) / S; qz = 0.25 * S;
        }
        double len = Math.Sqrt(qx * qx + qy * qy + qz * qz + qw * qw);
        return (t, new[] { (float)(qx / len), (float)(qy / len), (float)(qz / len), (float)(qw / len) }, s);
    }
}
