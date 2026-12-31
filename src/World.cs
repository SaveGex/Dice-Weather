using System;
using System.Collections.Generic;
using DiceKingdoms.Game;
using Unity.Mathematics;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Weather;

// Where the camera looks, what it can see, which island is under a point and how high its ground is there.
internal static class View
{
    public static Camera Cam;
    public static Vector3 Focus;
    public static float Wide = 60f, Height = 30f;
    static readonly float[] Planes = new float[20];
    static bool _planes;

    public static void Update()
    {
        if (Cam == null || !Cam.isActiveAndEnabled) Cam = Camera.main ?? Object.FindObjectOfType<Camera>();
        if (Cam == null) { _planes = false; return; }
        var t = Cam.transform;
        Vector3 f = t.forward, p = t.position;
        // A camera caught between two places for a frame can give NaN: keep the last good view then.
        if (float.IsNaN(p.x + p.y + p.z + f.x + f.y + f.z)) return;
        Focus = f.y < -0.05f ? p + f * (p.y / -f.y) : p + f * 80f;
        Focus.y = 0;
        Height = Mathf.Clamp(p.y, 5f, 400f);
        Wide = Mathf.Clamp(Height * 1.8f, 20f, 500f);
        try
        {
            var m = Cam.projectionMatrix * Cam.worldToCameraMatrix;
            Plane(0, m.m30 + m.m00, m.m31 + m.m01, m.m32 + m.m02, m.m33 + m.m03);
            Plane(1, m.m30 - m.m00, m.m31 - m.m01, m.m32 - m.m02, m.m33 - m.m03);
            Plane(2, m.m30 + m.m10, m.m31 + m.m11, m.m32 + m.m12, m.m33 + m.m13);
            Plane(3, m.m30 - m.m10, m.m31 - m.m11, m.m32 - m.m12, m.m33 - m.m13);
            Plane(4, m.m30 + m.m20, m.m31 + m.m21, m.m32 + m.m22, m.m33 + m.m23);
            _planes = true;
        }
        catch (System.Exception) { _planes = false; }
    }

    static void Plane(int i, float a, float b, float c, float d)
    {
        float l = Mathf.Sqrt(a * a + b * b + c * c);
        if (l < 1e-6f) l = 1f;
        Planes[i * 4] = a / l; Planes[i * 4 + 1] = b / l; Planes[i * 4 + 2] = c / l; Planes[i * 4 + 3] = d / l;
    }

    public static bool Near(Vector3 p, float extra = 0f) =>
        Mathf.Abs(p.x - Focus.x) < Wide * 0.6f + extra && Mathf.Abs(p.z - Focus.z) < Wide * 0.6f + extra;

    // On screen (a ball of this radius touches the camera's view).
    public static bool Visible(Vector3 p, float radius = 1f)
    {
        if (!_planes) return Near(p, radius);
        for (int i = 0; i < 5; i++)
        {
            int k = i * 4;
            if (Planes[k] * p.x + Planes[k + 1] * p.y + Planes[k + 2] * p.z + Planes[k + 3] < -radius) return false;
        }
        return true;
    }
}

internal static class Ground
{
    public const float WaterLevel = -0.06f;
    const int Res = 4; // height samples per tile side
    sealed class Entry { public IslandGrid Grid; public Vector3 Origin; public int Sx, Sy; public bool Snow; public float[] H; }
    static readonly List<Entry> Grids = new();
    static Material _paper;
    static float _nextForget;

    public static IEnumerable<IslandGrid> All { get { foreach (var e in Grids) if (e.Grid != null) yield return e.Grid; } }

    public static void Refresh()
    {
        Grids.Clear();
        foreach (var g in Resources.FindObjectsOfTypeAll<IslandGrid>())
        {
            if (g == null || !g.gameObject.scene.IsValid()) continue;
            bool snow = false;
            try { snow = g.island?.Skins?.Biome == DiceKingdoms.Interface.Biome.SNOW; } catch (System.Exception) { }
            var size = g.size;
            var e = new Entry { Grid = g, Origin = g.transform.position, Sx = size.x, Sy = size.y, Snow = snow, H = new float[size.x * size.y * Res * Res] };
            System.Array.Fill(e.H, float.NaN);
            Grids.Add(e);
        }
    }

    // Heights are remembered; the ground can change (the game builds and floods), so they are asked for again now and then.
    public static void Tick()
    {
        if (Time.unscaledTime < _nextForget) return;
        _nextForget = Time.unscaledTime + 12f;
        foreach (var e in Grids) System.Array.Fill(e.H, float.NaN);
    }

    static Entry EntryAt(Vector3 p)
    {
        foreach (var e in Grids)
        {
            float x = p.x - e.Origin.x, z = p.z - e.Origin.z;
            if (x >= 0 && z >= 0 && x < e.Sx && z < e.Sy) return e;
        }
        return null;
    }

    public static IslandGrid At(Vector3 p) => EntryAt(p)?.Grid;

    public static bool IsSnow(IslandGrid g)
    {
        foreach (var e in Grids) if (e.Grid == g) return e.Snow;
        return false;
    }

    // Raw ground height under a point, below -0.3 over the sea; NaN outside every island.
    static float Raw(Vector3 p, out Entry e)
    {
        e = EntryAt(p);
        if (e == null) return float.NaN;
        int ix = (int)((p.x - e.Origin.x) * Res), iz = (int)((p.z - e.Origin.z) * Res);
        int k = iz * e.Sx * Res + ix;
        if ((uint)k >= (uint)e.H.Length) return float.NaN;
        float h = e.H[k];
        if (float.IsNaN(h))
        {
            try { h = e.Grid.Height(new float2((ix + 0.5f) / Res, (iz + 0.5f) / Res)); } catch (System.Exception) { h = -9f; }
            e.H[k] = h;
        }
        return h;
    }

    // Ground height under a point; false over the sea (y is then the water level).
    public static bool Height(Vector3 p, out float y, out IslandGrid grid)
    {
        float h = Raw(p, out var e);
        grid = e?.Grid;
        y = WaterLevel;
        if (float.IsNaN(h) || h < -0.3f) return false;
        y = e.Origin.y + h;
        return true;
    }

    // Flat ground with room around the point: not the edge of a cliff or of a hill, where a leaf would hang in the air.
    public static bool Solid(Vector3 p, out float y)
    {
        if (!Height(p, out y, out _)) return false;
        const float m = 0.16f;
        for (int i = 0; i < 4; i++)
        {
            var q = new Vector3(p.x + (i == 0 ? m : i == 1 ? -m : 0f), 0f, p.z + (i == 2 ? m : i == 3 ? -m : 0f));
            if (!Height(q, out float h, out _) || Mathf.Abs(h - y) > 0.05f) return false;
        }
        return true;
    }

    // The lowest ground next to a point: where a leaf ends up that slid off an edge.
    public static float Below(Vector3 p, out bool land)
    {
        const float m = 0.22f;
        land = Height(p, out float low, out _);
        for (int i = 0; i < 4; i++)
        {
            var q = new Vector3(p.x + (i == 0 ? m : i == 1 ? -m : 0f), 0f, p.z + (i == 2 ? m : i == 3 ? -m : 0f));
            bool l = Height(q, out float h, out _);
            if (h < low) { low = h; land = l; }
        }
        return low;
    }

    // The islands' own paper material with the untouched palette: falling leaves, litter and the new trees use it, so
    // they are lit and coloured like everything else in the game.
    public static Material Paper()
    {
        if (_paper != null) return _paper;
        foreach (var e in Grids)
        {
            var r = e.Grid?.groundMeshFilter?.GetComponent<MeshRenderer>();
            if (r?.sharedMaterial == null) continue;
            _paper = new Material(r.sharedMaterial) { name = "dice-seasons-paper" };
            _paper.hideFlags = HideFlags.HideAndDontSave;
            return _paper;
        }
        return null;
    }

    public static int Layer()
    {
        foreach (var e in Grids) if (e.Grid?.natureParent != null) return e.Grid.natureParent.gameObject.layer;
        return 0;
    }
}

// Palette cells (x from the left, y from the bottom of the game's 8x8 palette).
internal static class Cells
{
    static readonly Vector2[] Table = Make();
    static Vector2[] Make() { var t = new Vector2[64]; for (int c = 0; c < 64; c++) t[c] = new(((c & 7) + 0.5f) / 8f, ((c >> 3) + 0.5f) / 8f); return t; }
    public static Vector2 Uv(byte cell) => Table[cell & 63];
    static byte C(int x, int y) => (byte)(x | (y << 3));
    public static readonly byte Trunk = C(0, 2), Snow = C(2, 2), White = C(5, 2), Rain = C(2, 1), SnowShade = C(4, 3);
    public static readonly byte SpringLight = C(1, 2), SpringDark = C(1, 1), SummerLight = C(4, 0), SummerDark = C(6, 1);
    public static readonly byte TurningLight = C(4, 1), TurningDark = C(5, 3);
    public static readonly byte YellowLight = C(1, 4), YellowDark = C(1, 3), OrangeLight = C(1, 5), OrangeDark = C(0, 6);
    public static readonly byte RedLight = C(1, 6), RedDark = C(0, 0), BrownLight = C(3, 0), BrownDark = C(0, 3);
    public static readonly byte PinkLight = C(3, 2), PinkDark = C(7, 2), BlossomLight = C(5, 2), BlossomDark = C(3, 1);
}

// Gradient noise like Mathf.PerlinNoise (0..1), but computed here: the game's own one is a native call, and the
// flakes and leaves ask for it thousands of times a frame.
internal static class Noise
{
    static readonly int[] P = new int[512];

    static Noise()
    {
        var r = new System.Random(1501690);
        var p = new int[256];
        for (int i = 0; i < 256; i++) p[i] = i;
        for (int i = 255; i > 0; i--) { int j = r.Next(i + 1); (p[i], p[j]) = (p[j], p[i]); }
        for (int i = 0; i < 512; i++) P[i] = p[i & 255];
    }

    static float Fade(float t) => t * t * t * (t * (t * 6f - 15f) + 10f);
    static float Grad(int h, float x, float y) => (h & 3) switch { 0 => x + y, 1 => -x + y, 2 => x - y, _ => -x - y };

    public static float Perlin(float x, float y)
    {
        int xi = (int)Math.Floor(x), yi = (int)Math.Floor(y);
        float xf = x - xi, yf = y - yi;
        xi &= 255; yi &= 255;
        float u = Fade(xf), v = Fade(yf);
        int aa = P[P[xi] + yi], ab = P[P[xi] + yi + 1], ba = P[P[xi + 1] + yi], bb = P[P[xi + 1] + yi + 1];
        float x1 = Lerp(Grad(aa, xf, yf), Grad(ba, xf - 1f, yf), u);
        float x2 = Lerp(Grad(ab, xf, yf - 1f), Grad(bb, xf - 1f, yf - 1f), u);
        return Lerp(x1, x2, v) * 0.5f + 0.5f;
    }

    static float Lerp(float a, float b, float t) => a + (b - a) * t;
}

// The wind: its direction wanders, its strength breathes, and gusts sweep across the map downwind. It is one field over
// the whole map, worked out on a grid (a few rows each frame, so every point is fresh twenty times a second): the rain,
// flames, spray and gust streaks read it, and so do Dice Seasons' trees, falling leaves and leaves on the ground, so
// that on any stretch of the map they all go the same way. Across the map the direction drifts by a few tens of
// degrees, over fifty units or so; under a storm the wind is stronger and pours outward from it. Looks only.
internal static class Wind
{
    static readonly float Seed = (float)new System.Random().NextDouble() * 1000f;
    public static Vector3 Dir = Vector3.right;
    public static float Strength = 0.3f, Storm, Angle;
    // The round's wind direction (radians): the wind wanders around it. Before a round is planned, it wanders freely.
    public static float Base = float.NaN;

    public const int GridN = 64;
    static float _ox, _oz, _cell = 2f;
    static int _row, _filled;

    public static void Update(float t)
    {
        float a = float.IsNaN(Base)
            ? Seed + (Noise.Perlin(t * 0.004f, Seed) - 0.5f) * 5f + (Noise.Perlin(t * 0.03f, Seed + 7f) - 0.5f) * 0.8f
            : Base + (Noise.Perlin(t * 0.01f, Seed) - 0.5f) * 0.9f + (Noise.Perlin(t * 0.03f, Seed + 7f) - 0.5f) * 0.5f;
        Angle = a;
        Dir = new Vector3(Mathf.Cos(a), 0f, Mathf.Sin(a));
        Strength = 0.12f + 0.55f * Noise.Perlin(t * 0.025f, Seed + 13f);
        Fill(t);
    }

    // A third of the grid's rows each frame.
    static void Fill(float t)
    {
        if (_row == 0)
        {
            var c = Sky.MapCentre;
            float r = Sky.MapRadius + 10f;
            _ox = c.x - r; _oz = c.z - r; _cell = 2f * r / (GridN - 1);
        }
        var g = Api.Wind;
        int rows = Mathf.Max(1, GridN / 3);
        for (int k = 0; k < rows && _row < GridN; k++, _row++)
            for (int x = 0; x < GridN; x++)
            {
                var w = Compute(new Vector3(_ox + x * _cell, 0f, _oz + _row * _cell), t, out float gust);
                int i = (_row * GridN + x) * 3;
                g[i] = w.x; g[i + 1] = w.z; g[i + 2] = gust;
            }
        if (_row >= GridN)
        {
            _row = 0;
            _filled++;
            var s = Api.State;
            s[11] = _ox; s[12] = _oz; s[13] = _cell; s[14] = _filled > 0 ? GridN : 0f;
        }
    }

    // The direction here: the map's wind, turned a little this way or that over long stretches, the turn drifting slowly.
    static float TurnAt(Vector3 p, float t) => (Noise.Perlin(p.x * 0.02f + Seed + 40f + t * 0.006f, p.z * 0.02f + Seed + 60f - t * 0.004f) - 0.5f) * 1.2f;

    public static Vector3 Compute(Vector3 p, float t, out float gust)
    {
        float a = Angle + TurnAt(p, t);
        var dir = new Vector3(Mathf.Cos(a), 0f, Mathf.Sin(a));
        gust = GustRaw(p, t);
        float storm = Thunder.DarkAt(p, t);
        var w = dir * ((Strength + storm) * (1f + gust * 1.6f));
        // Out from under a storm: the cold air coming down with its rain spreads along the ground, strongest at its edge.
        foreach (var c in Thunder.Cells)
        {
            float k = c.Grown(t) * c.Power * (c.Thunder ? 1f : 0.5f);
            if (k <= 0.02f) continue;
            var o = c.Centre(t);
            float dx = p.x - o.x, dz = p.z - o.z, d = Mathf.Sqrt(dx * dx + dz * dz), u = d / c.Radius;
            if (u < 0.05f || u > 2.2f) continue;
            float bump = Mathf.SmoothStep(0f, 1f, Mathf.Clamp01((u - 0.2f) / 0.7f)) * (1f - Mathf.SmoothStep(0f, 1f, Mathf.Clamp01((u - 1.1f) / 1.1f)));
            w += new Vector3(dx / d, 0f, dz / d) * (k * bump * 0.9f * (1f + gust));
        }
        return w;
    }

    // The wind at a point (units a second, before each thing's own scale) and how gusty it is there, from the grid.
    public static Vector3 Sample(Vector3 p, out float gust)
    {
        if (_filled == 0) return Compute(p, Time.time, out gust);
        float fx = Mathf.Clamp((p.x - _ox) / _cell, 0f, GridN - 1.001f), fz = Mathf.Clamp((p.z - _oz) / _cell, 0f, GridN - 1.001f);
        int x = (int)fx, z = (int)fz;
        float u = fx - x, v = fz - z;
        var g = Api.Wind;
        int i00 = (z * GridN + x) * 3, i10 = i00 + 3, i01 = i00 + GridN * 3, i11 = i01 + 3;
        float w00 = (1f - u) * (1f - v), w10 = u * (1f - v), w01 = (1f - u) * v, w11 = u * v;
        gust = g[i00 + 2] * w00 + g[i10 + 2] * w10 + g[i01 + 2] * w01 + g[i11 + 2] * w11;
        return new Vector3(g[i00] * w00 + g[i10] * w10 + g[i01] * w01 + g[i11] * w11, 0f,
            g[i00 + 1] * w00 + g[i10 + 1] * w10 + g[i01 + 1] * w01 + g[i11 + 1] * w11);
    }

    public static Vector3 At(Vector3 p, float t) => Sample(p, out _);
    public static float Gust(Vector3 p, float t) { Sample(p, out float g); return g; }

    // 0 in calm air, up to about 1.2 inside a gust. Gust fronts travel downwind.
    static float GustRaw(Vector3 p, float t)
    {
        float along = p.x * Dir.x + p.z * Dir.z, across = p.z * Dir.x - p.x * Dir.z;
        float n = Noise.Perlin((along - t * 3.5f) * 0.07f + Seed, across * 0.045f + t * 0.04f);
        return Mathf.Max(0f, n - 0.52f) * 2.6f;
    }

    // Small eddies, -1..1 on each axis.
    public static Vector3 Eddy(Vector3 p, float t)
    {
        float x = Noise.Perlin(p.x * 0.35f + t * 0.5f, p.z * 0.35f + Seed) - 0.5f;
        float y = Noise.Perlin(p.z * 0.35f - t * 0.4f, p.y * 0.5f + Seed + 3f) - 0.5f;
        float z = Noise.Perlin(p.y * 0.5f + Seed + 9f, p.x * 0.35f - t * 0.45f) - 0.5f;
        return new Vector3(x, y * 0.6f, z) * 2f;
    }
}

// Where the buildings stand and how far each reaches from its middle (from its meshes, not its fire and smoke): the
// twister keeps off them and rain water does not lie under them. Looked for once a second at most.
internal static class Buildings
{
    public static readonly List<(Vector3 At, float R)> All = new();
    static readonly Dictionary<int, float> Reach = new();
    static float _next;
    public static int Version { get; private set; }

    public static void Find(float t, float every = 1f)
    {
        if (t < _next) return;
        _next = t + every;
        int before = All.Count;
        float sum = 0f;
        All.Clear();
        foreach (var bv in Object.FindObjectsOfType<DiceKingdoms.Game.BuildingVisual>())
        {
            if (bv == null || !bv.isActiveAndEnabled) continue;
            var at = (Vector3)bv.transform.position;
            int id = bv.GetInstanceID();
            if (!Reach.TryGetValue(id, out float r))
            {
                r = 0.5f;
                bool any = false;
                Bounds b = default;
                foreach (var mr in bv.GetComponentsInChildren<MeshRenderer>())
                {
                    if (mr == null) continue;
                    if (!any) { b = mr.bounds; any = true; } else b.Encapsulate(mr.bounds);
                }
                if (any) r = Mathf.Clamp(Mathf.Max(Mathf.Max(b.max.x - at.x, at.x - b.min.x), Mathf.Max(b.max.z - at.z, at.z - b.min.z)), 0.4f, 3f);
                Reach[id] = r;
            }
            All.Add((at, r));
            sum += at.x * 0.37f + at.z * 0.71f + r;
        }
        int sig = All.Count * 7919 + (int)(sum * 10f);
        if (sig != _sig) { _sig = sig; Version++; }
    }
    static int _sig;

    public static void Refresh() => _next = 0f;
}
