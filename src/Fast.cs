using System;
using UV2 = UnityEngine.Vector2;
using UV3 = UnityEngine.Vector3;
using UQ = UnityEngine.Quaternion;

namespace Weather;

// Vector maths done in the mod itself. In this IL2CPP game every UnityEngine.Vector3, Quaternion and Mathf member (even
// `new Vector3(...)`, `a + b` and `Mathf.Sin`) is a reflective call into the engine that also allocates its result:
// a few thousand leaves asked for tens of thousands of them a frame. These types have the same names and layout, so the
// mod's code uses them by itself; they turn into the engine's types only where an engine API takes them.

internal struct Vector3
{
    public float x, y, z;
    public Vector3(float x, float y, float z) { this.x = x; this.y = y; this.z = z; }
    public Vector3(float x, float y) { this.x = x; this.y = y; z = 0f; }

    public static Vector3 zero => default;
    public static Vector3 one => new(1f, 1f, 1f);
    public static Vector3 up => new(0f, 1f, 0f);
    public static Vector3 down => new(0f, -1f, 0f);
    public static Vector3 right => new(1f, 0f, 0f);
    public static Vector3 left => new(-1f, 0f, 0f);
    public static Vector3 forward => new(0f, 0f, 1f);
    public static Vector3 back => new(0f, 0f, -1f);

    public static Vector3 operator +(Vector3 a, Vector3 b) => new(a.x + b.x, a.y + b.y, a.z + b.z);
    public static Vector3 operator -(Vector3 a, Vector3 b) => new(a.x - b.x, a.y - b.y, a.z - b.z);
    public static Vector3 operator -(Vector3 a) => new(-a.x, -a.y, -a.z);
    public static Vector3 operator *(Vector3 a, float k) => new(a.x * k, a.y * k, a.z * k);
    public static Vector3 operator *(float k, Vector3 a) => new(a.x * k, a.y * k, a.z * k);
    public static Vector3 operator /(Vector3 a, float k) { float i = 1f / k; return new(a.x * i, a.y * i, a.z * i); }

    public float sqrMagnitude => x * x + y * y + z * z;
    public float magnitude => MathF.Sqrt(x * x + y * y + z * z);
    public Vector3 normalized { get { float l = magnitude; return l > 1e-6f ? this * (1f / l) : default; } }

    public static float Dot(Vector3 a, Vector3 b) => a.x * b.x + a.y * b.y + a.z * b.z;
    public static Vector3 Cross(Vector3 a, Vector3 b) => new(a.y * b.z - a.z * b.y, a.z * b.x - a.x * b.z, a.x * b.y - a.y * b.x);
    public static Vector3 Lerp(Vector3 a, Vector3 b, float t) { t = Mathf.Clamp01(t); return new(a.x + (b.x - a.x) * t, a.y + (b.y - a.y) * t, a.z + (b.z - a.z) * t); }
    public static float Distance(Vector3 a, Vector3 b) => (a - b).magnitude;

    public UV3 U { get { UV3 v = default; v.x = x; v.y = y; v.z = z; return v; } }
    public static implicit operator UV3(Vector3 v) => v.U;
    public static implicit operator Vector3(UV3 v) => new(v.x, v.y, v.z);
    public override string ToString() => $"({x:0.00}, {y:0.00}, {z:0.00})";
}

internal struct Vector2
{
    public float x, y;
    public Vector2(float x, float y) { this.x = x; this.y = y; }
    public static Vector2 zero => default;
    public static Vector2 operator +(Vector2 a, Vector2 b) => new(a.x + b.x, a.y + b.y);
    public static Vector2 operator -(Vector2 a, Vector2 b) => new(a.x - b.x, a.y - b.y);
    public static Vector2 operator *(Vector2 a, float k) => new(a.x * k, a.y * k);
    public float magnitude => MathF.Sqrt(x * x + y * y);
    public Vector2 normalized { get { float l = magnitude; return l > 1e-6f ? this * (1f / l) : default; } }
    public UV2 U { get { UV2 v = default; v.x = x; v.y = y; return v; } }
    public static implicit operator UV2(Vector2 v) => v.U;
    public static implicit operator Vector2(UV2 v) => new(v.x, v.y);
}

internal struct Quaternion
{
    public float x, y, z, w;
    public Quaternion(float x, float y, float z, float w) { this.x = x; this.y = y; this.z = z; this.w = w; }
    public static Quaternion identity => new(0f, 0f, 0f, 1f);

    public static Quaternion operator *(Quaternion l, Quaternion r) => new(
        l.w * r.x + l.x * r.w + l.y * r.z - l.z * r.y,
        l.w * r.y + l.y * r.w + l.z * r.x - l.x * r.z,
        l.w * r.z + l.z * r.w + l.x * r.y - l.y * r.x,
        l.w * r.w - l.x * r.x - l.y * r.y - l.z * r.z);

    public static Vector3 operator *(Quaternion q, Vector3 p)
    {
        float x2 = q.x * 2f, y2 = q.y * 2f, z2 = q.z * 2f;
        float xx = q.x * x2, yy = q.y * y2, zz = q.z * z2, xy = q.x * y2, xz = q.x * z2, yz = q.y * z2;
        float wx = q.w * x2, wy = q.w * y2, wz = q.w * z2;
        return new(
            (1f - (yy + zz)) * p.x + (xy - wz) * p.y + (xz + wy) * p.z,
            (xy + wz) * p.x + (1f - (xx + zz)) * p.y + (yz - wx) * p.z,
            (xz - wy) * p.x + (yz + wx) * p.y + (1f - (xx + yy)) * p.z);
    }

    public static Quaternion Inverse(Quaternion q) => new(-q.x, -q.y, -q.z, q.w);

    public static Quaternion AngleAxis(float degrees, Vector3 axis)
    {
        var n = axis.normalized;
        float h = degrees * (MathF.PI / 360f), s = MathF.Sin(h);
        return new(n.x * s, n.y * s, n.z * s, MathF.Cos(h));
    }

    // Unity's order: z first, then x, then y.
    public static Quaternion Euler(float ex, float ey, float ez) => AngleAxis(ey, Vector3.up) * AngleAxis(ex, Vector3.right) * AngleAxis(ez, Vector3.forward);
    public static Quaternion Euler(Vector3 e) => Euler(e.x, e.y, e.z);

    public Quaternion normalized
    {
        get
        {
            float l = MathF.Sqrt(x * x + y * y + z * z + w * w);
            return l > 1e-6f ? new(x / l, y / l, z / l, w / l) : identity;
        }
    }

    // Heading of the forward axis around the vertical, in degrees.
    public float Yaw { get { var f = this * Vector3.forward; return MathF.Atan2(f.x, f.z) * (180f / MathF.PI); } }

    public UQ U { get { UQ q = default; q.x = x; q.y = y; q.z = z; q.w = w; return q; } }
    public static implicit operator UQ(Quaternion q) => q.U;
    public static implicit operator Quaternion(UQ q) => new(q.x, q.y, q.z, q.w);
}

internal static class Mathf
{
    public const float PI = MathF.PI, Deg2Rad = MathF.PI / 180f, Rad2Deg = 180f / MathF.PI;
    public static float Sin(float v) => MathF.Sin(v);
    public static float Cos(float v) => MathF.Cos(v);
    public static float Atan2(float y, float x) => MathF.Atan2(y, x);
    public static float Sqrt(float v) => MathF.Sqrt(v);
    public static float Exp(float v) => MathF.Exp(v);
    public static float Pow(float a, float b) => MathF.Pow(a, b);
    public static float Abs(float v) => v < 0f ? -v : v;
    public static int Abs(int v) => v < 0 ? -v : v;
    public static float Sign(float v) => v >= 0f ? 1f : -1f;
    public static float Min(float a, float b) => a < b ? a : b;
    public static float Max(float a, float b) => a > b ? a : b;
    public static int Min(int a, int b) => a < b ? a : b;
    public static int Max(int a, int b) => a > b ? a : b;
    public static float Clamp(float v, float a, float b) => v < a ? a : v > b ? b : v;
    public static int Clamp(int v, int a, int b) => v < a ? a : v > b ? b : v;
    public static float Clamp01(float v) => v < 0f ? 0f : v > 1f ? 1f : v;
    public static float Lerp(float a, float b, float t) => a + (b - a) * Clamp01(t);
    public static float InverseLerp(float a, float b, float v) => a != b ? Clamp01((v - a) / (b - a)) : 0f;
    public static float SmoothStep(float from, float to, float t) { t = Clamp01(t); t = -2f * t * t * t + 3f * t * t; return to * t + from * (1f - t); }
    public static int FloorToInt(float v) => (int)MathF.Floor(v);
    public static float Floor(float v) => MathF.Floor(v);
    // A NaN on either side settles on the other (MathF.Sign throws on NaN, and a NaN once in a smoothed value would stay).
    public static float MoveTowards(float from, float to, float step)
    {
        if (float.IsNaN(to)) return float.IsNaN(from) ? 0f : from;
        if (float.IsNaN(from)) return to;
        float d = to - from;
        return MathF.Abs(d) <= step ? to : from + (d > 0f ? step : -step);
    }
    public static int CeilToInt(float v) => (int)MathF.Ceiling(v);
    public static int RoundToInt(float v) => (int)MathF.Round(v);
    public static float PerlinNoise(float x, float y) => Noise.Perlin(x, y);
}

// Random directions without asking the engine.
internal static class Rand
{
    static readonly System.Random Shared = new();
    public static float Value => (float)Shared.NextDouble();

    public static Vector3 OnSphere(System.Random r = null)
    {
        r ??= Shared;
        float z = (float)r.NextDouble() * 2f - 1f, a = (float)r.NextDouble() * MathF.PI * 2f, s = MathF.Sqrt(1f - z * z);
        return new(s * MathF.Cos(a), s * MathF.Sin(a), z);
    }

    public static Vector3 InSphere(System.Random r = null) { r ??= Shared; return OnSphere(r) * MathF.Cbrt((float)r.NextDouble()); }

    public static Vector2 OnCircle(System.Random r = null)
    {
        r ??= Shared;
        float a = (float)r.NextDouble() * MathF.PI * 2f;
        return new(MathF.Cos(a), MathF.Sin(a));
    }

    public static Quaternion Rotation(System.Random r = null)
    {
        r ??= Shared;
        float u1 = (float)r.NextDouble(), u2 = (float)r.NextDouble() * MathF.PI * 2f, u3 = (float)r.NextDouble() * MathF.PI * 2f;
        float a = MathF.Sqrt(1f - u1), b = MathF.Sqrt(u1);
        return new(a * MathF.Sin(u2), a * MathF.Cos(u2), b * MathF.Sin(u3), b * MathF.Cos(u3));
    }
}
