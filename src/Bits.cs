using System;
using System.Collections.Generic;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;
using UV2 = UnityEngine.Vector2;
using UV3 = UnityEngine.Vector3;

namespace Weather;

internal enum BitKind : byte { None, Drop, Splash, Spark, Chip, Orbit, Spray }

// Every small moving thing of the weather in three meshes rebuilt each frame in managed code: one lit like the islands'
// paper (debris, spray), one of clear glassy water (rain drops and their splashes, catching the light) and one that
// glows (sparks). Rain drops are streaks along their fall, turned to face the camera; the rest are little cards tumbling
// about.
internal static class Bits
{
    const int MaxLit = 3000, MaxWet = 6000, MaxGlow = 600;

    struct P
    {
        public BitKind Kind;
        public Vector3 Pos, Vel;
        public Quaternion Rot;
        public Vector3 Spin;          // axis times degrees a second
        public float Size, Age, Life, GroundY;
        // Orbiting debris: angle and height around a twister, how fast they climb and turn.
        public float Angle, Height, Turn, Rise, Radius;
        public byte Cell;
    }

    sealed class Pool
    {
        public readonly int Max;
        public readonly P[] Ps;
        public readonly Stack<int> Free = new();
        public readonly Vector3[] V, N;
        public readonly Vector2[] Uv;
        public Il2CppStructArray<UV3> GV, GN;
        public Il2CppStructArray<UV2> GUv;
        public GameObject Go;
        public Mesh Mesh;
        public bool UvDirty;
        public int Alive;
        public Pool(int max) { Max = max; Ps = new P[max]; V = new Vector3[max * 4]; N = new Vector3[max * 4]; Uv = new Vector2[max * 4]; }
    }

    static Pool _lit, _wet, _glow;
    static bool _broken;
    static readonly System.Random R = new();
    static readonly Vector3 Away = new(0f, -9999f, 0f);
    static Texture2D _white;
    static MaterialPropertyBlock _glowBlock;
    static readonly int ColourPalette = Shader.PropertyToID("_ColorPalette"), EmissionPalette = Shader.PropertyToID("_EmissionPalette"),
        EmissionTint = Shader.PropertyToID("_EmissionTint"), EmissionFactor = Shader.PropertyToID("_EmissionFactor");
    public static int Alive => (_lit?.Alive ?? 0) + (_wet?.Alive ?? 0) + (_glow?.Alive ?? 0);
    static float Rnd => (float)R.NextDouble();

    // An 8x8 palette of white, for things that glow.
    public static Texture2D White()
    {
        if (_white != null) return _white;
        _white = new Texture2D(8, 8, TextureFormat.RGBA32, false, false) { filterMode = FilterMode.Point, name = "dice-weather-white" };
        _white.hideFlags = HideFlags.HideAndDontSave;
        var px = new Color[64];
        for (int i = 0; i < 64; i++) px[i] = Color.white;
        _white.SetPixels(px);
        _white.Apply(false);
        return _white;
    }

    // A block that makes paper glow in a colour (sparks, lightning).
    public static void Glow(MaterialPropertyBlock block, Color colour, float factor)
    {
        block.SetTexture(ColourPalette, White());
        block.SetTexture(EmissionPalette, White());
        block.SetColor(EmissionTint, colour);
        block.SetFloat(EmissionFactor, factor);
    }

    static Pool Make(int max, string name, bool glow, Material material = null)
    {
        var paper = material ?? Ground.Paper();
        if (paper == null) return null;
        var p = new Pool(max);
        p.Go = new GameObject(name);
        Object.DontDestroyOnLoad(p.Go);
        p.Go.layer = Ground.Layer();
        p.Mesh = new Mesh { name = name };
        p.Mesh.MarkDynamic();
        p.GV = new Il2CppStructArray<UV3>(max * 4);
        p.GN = new Il2CppStructArray<UV3>(max * 4);
        p.GUv = new Il2CppStructArray<UV2>(max * 4);
        var tris = new int[max * 12];
        for (int i = 0; i < max; i++)
        {
            int b = i * 4, o = i * 12;
            // Both faces, so a card is seen from either side.
            tris[o] = b; tris[o + 1] = b + 1; tris[o + 2] = b + 2; tris[o + 3] = b; tris[o + 4] = b + 2; tris[o + 5] = b + 3;
            tris[o + 6] = b; tris[o + 7] = b + 2; tris[o + 8] = b + 1; tris[o + 9] = b; tris[o + 10] = b + 3; tris[o + 11] = b + 2;
        }
        for (int i = 0; i < max * 4; i++) { p.V[i] = Away; p.N[i] = Vector3.up; }
        Copy(p.V, p.GV); Copy(p.N, p.GN); Copy(p.Uv, p.GUv);
        p.Mesh.vertices = p.GV; p.Mesh.normals = p.GN; p.Mesh.uv = p.GUv;
        p.Mesh.triangles = new Il2CppStructArray<int>(tris);
        p.Mesh.bounds = new Bounds(Vector3.zero, Vector3.one * 5000f);
        p.Go.AddComponent<MeshFilter>().sharedMesh = p.Mesh;
        var r = p.Go.AddComponent<MeshRenderer>();
        r.sharedMaterial = paper;
        r.shadowCastingMode = ShadowCastingMode.Off;
        if (glow)
        {
            _glowBlock ??= new MaterialPropertyBlock();
            Glow(_glowBlock, new Color(0.75f, 0.85f, 1f), 6f);
            r.SetPropertyBlock(_glowBlock);
        }
        for (int i = max - 1; i >= 0; i--) { p.Ps[i].Kind = BitKind.None; p.Free.Push(i); }
        return p;
    }

    static bool Ready()
    {
        if (_broken) return false;
        if (_lit != null) return true;
        try
        {
            _lit = Make(MaxLit, "dice-weather-bits", false);
            _glow = Make(MaxGlow, "dice-weather-sparks", true);
            // Clear water if the game can draw it, else the paper (white streaks) as before.
            var glass = Water.Glass();
            _wet = Make(MaxWet, "dice-weather-rain", false, glass) ?? Make(MaxWet, "dice-weather-rain", false);
            return _lit != null && _glow != null && _wet != null;
        }
        catch (Exception e) { _broken = true; Plugin.Report("bits mesh", e); return false; }
    }

    public static void Clear()
    {
        foreach (var p in new[] { _lit, _wet, _glow })
        {
            if (p == null) continue;
            if (p.Go != null) Object.Destroy(p.Go);
            if (p.Mesh != null) Object.Destroy(p.Mesh);
        }
        _lit = _wet = _glow = null;
    }

    public static int Free => _lit?.Free.Count ?? MaxLit;
    public static int FreeWet => _wet?.Free.Count ?? MaxWet;

    static int Take(Pool pool, BitKind kind, Vector3 pos, Vector3 vel, byte cell, float size, float life)
    {
        if (pool.Free.Count == 0) return -1;
        int i = pool.Free.Pop();
        ref var p = ref pool.Ps[i];
        p = new P { Kind = kind, Pos = pos, Vel = vel, Cell = cell, Size = size, Life = life, Rot = Rand.Rotation(R), GroundY = float.NaN };
        if (kind is BitKind.Chip or BitKind.Orbit or BitKind.Spray or BitKind.Spark)
            p.Spin = Rand.OnSphere() * (Rnd * 600f + 200f);
        var uv = Cells.Uv(cell);
        for (int k = 0; k < 4; k++) pool.Uv[i * 4 + k] = uv;
        pool.UvDirty = true;
        pool.Alive++;
        return i;
    }

    public static void Drop(Vector3 pos, Vector3 vel, float groundY, float life = 3f)
    {
        if (!Ready()) return;
        int i = Take(_wet, BitKind.Drop, pos, vel, Cells.White, 0.026f + Rnd * 0.012f, life);
        if (i >= 0) _wet.Ps[i].GroundY = groundY;
    }

    public static void Splash(Vector3 pos, bool water)
    {
        if (!Ready()) return;
        int i = Take(_wet, BitKind.Splash, pos + Vector3.up * 0.015f, Vector3.zero, Cells.White, water ? 0.06f : 0.04f, 0.25f);
        if (i >= 0) _wet.Ps[i].Rot = Quaternion.identity;
    }

    // A droplet thrown up where a drop lands.
    static void Bounce(Vector3 at, bool water)
    {
        int i = Take(_wet, BitKind.Spray, at + Vector3.up * 0.02f, new Vector3((Rnd - 0.5f) * 0.8f, 0.8f + Rnd * 0.8f, (Rnd - 0.5f) * 0.8f), Cells.White, 0.012f + Rnd * 0.01f, 0.5f);
        if (i >= 0) _wet.Ps[i].GroundY = at.y;
    }

    public static void Spark(Vector3 pos, Vector3 vel, float life = 0.35f)
    {
        if (!Ready()) return;
        Take(_glow, BitKind.Spark, pos, vel, Cells.White, 0.025f + Rnd * 0.025f, life);
    }

    public static void Chip(Vector3 pos, Vector3 vel, byte cell, float size, float life = 6f)
    {
        if (!Ready()) return;
        Take(_lit, BitKind.Chip, pos, vel, cell, size, life);
    }

    public static void Spray(Vector3 pos, Vector3 vel, float size, float life = -1f)
    {
        if (!Ready()) return;
        Take(_lit, BitKind.Spray, pos, vel, Cells.White, size, life > 0f ? life : 1.2f + Rnd * 0.8f);
    }

    // Debris caught in a twister: it circles the funnel, climbing, and is flung out at the top.
    public static void Orbit(float angle, float height, float radius, float turn, float rise, byte cell, float size)
    {
        if (!Ready()) return;
        int i = Take(_lit, BitKind.Orbit, Twister.Base, Vector3.zero, cell, size, 30f);
        if (i < 0) return;
        ref var p = ref _lit.Ps[i];
        p.Angle = angle; p.Height = height; p.Radius = radius; p.Turn = turn; p.Rise = rise;
    }

    public static void Frame(float dt, float t)
    {
        if (_lit == null) return;
        var cam = View.Cam;
        Vector3 camPos = cam != null ? (Vector3)cam.transform.position : Vector3.up * 30f;
        Step(_lit, dt, t, camPos);
        Step(_wet, dt, t, camPos);
        Step(_glow, dt, t, camPos);
    }

    static void Step(Pool pool, float dt, float t, Vector3 camPos)
    {
        if (pool.Alive == 0 && !pool.UvDirty) return;
        var gravity = new Vector3(0f, -9.8f, 0f);
        for (int i = 0; i < pool.Max; i++)
        {
            ref var p = ref pool.Ps[i];
            if (p.Kind == BitKind.None) continue;
            p.Age += dt;
            int b = i * 4;
            if (p.Age > p.Life) { Kill(pool, i); continue; }
            switch (p.Kind)
            {
                case BitKind.Drop:
                {
                    p.Pos += p.Vel * dt;
                    if (p.Pos.y <= p.GroundY)
                    {
                        bool water = p.GroundY <= Ground.WaterLevel + 0.01f;
                        var at = new Vector3(p.Pos.x, p.GroundY, p.Pos.z);
                        Kill(pool, i);
                        if (R.Next(3) == 0) Splash(at, water);
                        // Now and then a drop bounces up in a few droplets.
                        if (R.Next(14) == 0 && pool.Free.Count > 50) for (int d = 0; d < 2; d++) Bounce(at, water);
                        continue;
                    }
                    // A streak from where the drop was a moment ago to where it is, facing the camera.
                    var tail = p.Pos - p.Vel * 0.055f;
                    var along = p.Pos - tail;
                    var side = Vector3.Cross(along, p.Pos - camPos).normalized * p.Size;
                    pool.V[b] = tail - side; pool.V[b + 1] = tail + side; pool.V[b + 2] = p.Pos + side; pool.V[b + 3] = p.Pos - side;
                    // Tilted up toward the sky, so the drop mirrors the bright sky and glints.
                    var n = ((camPos - p.Pos).normalized + Vector3.up * 0.7f).normalized;
                    pool.N[b] = pool.N[b + 1] = pool.N[b + 2] = pool.N[b + 3] = n;
                    continue;
                }
                case BitKind.Splash:
                {
                    // A ring of water opening on the ground: a flat card that grows and is gone.
                    float k = p.Age / p.Life, s = p.Size * (0.4f + k * 1.6f) * (1f - k * 0.5f);
                    Quad(pool, b, p.Pos, Quaternion.identity, s, s * 0.25f);
                    continue;
                }
                case BitKind.Orbit:
                {
                    p.Angle += p.Turn * dt / Mathf.Max(0.3f, p.Radius);
                    p.Height += p.Rise * dt;
                    float top = Twister.Top;
                    float radius = p.Radius * (0.35f + 0.65f * Mathf.Pow(Mathf.Clamp01(p.Height / top), 0.8f)) * Twister.Width;
                    var c = Twister.Base;
                    var at = c + new Vector3(Mathf.Cos(p.Angle) * radius, p.Height, Mathf.Sin(p.Angle) * radius);
                    if (p.Height > top || !Twister.Active)
                    {
                        // Flung out of the top (or let go when the twister dies).
                        var tangent = new Vector3(-Mathf.Sin(p.Angle), 0f, Mathf.Cos(p.Angle));
                        p.Kind = BitKind.Chip;
                        p.Vel = tangent * p.Turn * 0.6f + new Vector3(Mathf.Cos(p.Angle), 0.3f, Mathf.Sin(p.Angle)) * 2f;
                        p.Age = 0f; p.Life = 4f;
                    }
                    p.Pos = at;
                    p.Rot = (p.Rot * Quaternion.AngleAxis(p.Spin.magnitude * dt, p.Spin)).normalized;
                    Quad(pool, b, p.Pos, p.Rot, p.Size, p.Size * 0.7f);
                    continue;
                }
                default:
                {
                    // Chips, spray, sparks: fly, fall, tumble; land on the ground or in the sea and are gone.
                    float drag = p.Kind == BitKind.Spray ? 1.2f : p.Kind == BitKind.Spark ? 0.6f : 0.35f;
                    p.Vel += (gravity * (p.Kind == BitKind.Spark ? 0.25f : 1f) + Wind.Dir * (Wind.Strength * 2f) - p.Vel * drag) * dt;
                    p.Pos += p.Vel * dt;
                    if (float.IsNaN(p.GroundY) || ((int)(p.Age * 10f) & 3) == 0)
                    {
                        Ground.Height(p.Pos, out float gy, out _);
                        p.GroundY = gy;
                    }
                    if (p.Pos.y < p.GroundY) { Kill(pool, i); continue; }
                    p.Rot = (p.Rot * Quaternion.AngleAxis(p.Spin.magnitude * dt, p.Spin)).normalized;
                    float s = p.Kind == BitKind.Spark ? p.Size * (1f - p.Age / p.Life) : p.Size;
                    Quad(pool, b, p.Pos, p.Rot, s, s * (p.Kind == BitKind.Spark ? 0.35f : 0.7f));
                    continue;
                }
            }
        }
        Copy(pool.V, pool.GV);
        Copy(pool.N, pool.GN);
        pool.Mesh.vertices = pool.GV;
        pool.Mesh.normals = pool.GN;
        if (pool.UvDirty)
        {
            Copy(pool.Uv, pool.GUv);
            pool.Mesh.uv = pool.GUv;
            pool.UvDirty = false;
        }
    }

    static void Quad(Pool pool, int b, Vector3 c, Quaternion rot, float w, float h)
    {
        var x = rot * new Vector3(w, 0f, 0f);
        var z = rot * new Vector3(0f, 0f, h);
        pool.V[b] = c - x - z; pool.V[b + 1] = c + x - z; pool.V[b + 2] = c + x + z; pool.V[b + 3] = c - x + z;
        var n = rot * Vector3.up;
        pool.N[b] = pool.N[b + 1] = pool.N[b + 2] = pool.N[b + 3] = n;
    }

    static void Kill(Pool pool, int i)
    {
        pool.Ps[i].Kind = BitKind.None;
        int b = i * 4;
        pool.V[b] = pool.V[b + 1] = pool.V[b + 2] = pool.V[b + 3] = Away;
        pool.Free.Push(i);
        pool.Alive--;
    }

    internal static unsafe void Copy(Vector3[] from, Il2CppStructArray<UV3> to)
    {
        fixed (Vector3* src = from) Buffer.MemoryCopy(src, (void*)(to.Pointer + 4 * IntPtr.Size), from.Length * 12L, from.Length * 12L);
    }

    internal static unsafe void Copy(Vector2[] from, Il2CppStructArray<UV2> to)
    {
        fixed (Vector2* src = from) Buffer.MemoryCopy(src, (void*)(to.Pointer + 4 * IntPtr.Size), from.Length * 8L, from.Length * 8L);
    }
}
