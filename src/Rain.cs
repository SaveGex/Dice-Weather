using System;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;
using UV2 = UnityEngine.Vector2;
using UV3 = UnityEngine.Vector3;

namespace Weather;

// Rain as it looks: thin see-through streaks, brighter at the drop and fading along its blur, each blown by the wind
// where it is (the same wind that moves everything else), so a gust sweeping through bends the rain on its way and the
// slant differs a little from one stretch of the map to the next. Drops close to the camera fade out rather than cross
// the picture like bars. Where a drop lands it rings the ground or the sea for a moment, now and then throws up a
// droplet or two, and on the land its water goes into the ground's water (see Wet).
internal static class Rain
{
    const int Max = 9000;
    enum Kind : byte { None, Drop, Ring, Bead, Streak, Trickle }

    struct D
    {
        public Kind Kind;
        public Vector3 Pos, Vel;
        public float GroundY, Size, Age, Life, Wobble;
        public bool Checked;
    }

    static readonly D[] Ds = new D[Max];
    static readonly System.Collections.Generic.Stack<int> Free = new();
    static readonly UV3[] V = new UV3[Max * 4];
    static readonly Color[] C = new Color[Max * 4];
    static Il2CppStructArray<UV3> _gv;
    static Il2CppStructArray<Color> _gc;
    static GameObject _go;
    static Mesh _mesh;
    static bool _broken;
    static int _alive;
    static readonly System.Random R = new();
    static float Rnd => (float)R.NextDouble();
    static readonly UV3 Away = new(0f, -9999f, 0f);
    public static int Alive => _alive;
    public static int FreeCount => _go == null ? Max : Free.Count;
    public static float Cover = 0.34f, Width = 0.011f, Blur = 0.042f, NearFade = 6f, Far = 0.0011f;

    static bool Ready()
    {
        if (_broken) return false;
        if (_go != null) return true;
        try
        {
            var mat = Tube.Mat();
            if (mat == null) { _broken = true; return false; }
            _go = new GameObject("dice-weather-rain-drops");
            Object.DontDestroyOnLoad(_go);
            _mesh = new Mesh { name = "dice-weather-rain-drops", indexFormat = IndexFormat.UInt32 };
            _mesh.MarkDynamic();
            _gv = new Il2CppStructArray<UV3>(Max * 4);
            _gc = new Il2CppStructArray<Color>(Max * 4);
            var uv = new Il2CppStructArray<UV2>(Max * 4);
            for (int i = 0; i < Max * 4; i++) { V[i] = Away; uv[i] = new UV2(0.5f, 0.5f); }
            var tris = new int[Max * 6];
            for (int q = 0; q < Max; q++)
            {
                int b = q * 4, o = q * 6;
                tris[o] = b; tris[o + 1] = b + 1; tris[o + 2] = b + 2; tris[o + 3] = b; tris[o + 4] = b + 2; tris[o + 5] = b + 3;
            }
            Tube.Copy(V, _gv); Tube.Copy(C, _gc);
            _mesh.vertices = _gv; _mesh.colors = _gc; _mesh.uv = uv;
            _mesh.triangles = new Il2CppStructArray<int>(tris);
            _mesh.bounds = new Bounds(UV3.zero, UV3.one * 5000f);
            _go.AddComponent<MeshFilter>().sharedMesh = _mesh;
            var r = _go.AddComponent<MeshRenderer>();
            r.sharedMaterial = mat;
            r.shadowCastingMode = ShadowCastingMode.Off;
            r.receiveShadows = false;
            Free.Clear();
            for (int i = Max - 1; i >= 0; i--) { Ds[i].Kind = Kind.None; Free.Push(i); }
            _alive = 0;
            return true;
        }
        catch (Exception e) { _broken = true; Plugin.Report("rain mesh", e); return false; }
    }

    static int Take(Kind kind, Vector3 pos, Vector3 vel, float size, float life)
    {
        if (!Ready() || Free.Count == 0) return -1;
        int i = Free.Pop();
        Ds[i] = new D { Kind = kind, Pos = pos, Vel = vel, Size = size, Life = life, GroundY = float.NaN, Wobble = Rnd * 6.283f };
        _alive++;
        return i;
    }

    // A drop falling from here; it lands on whatever is under it when it gets there.
    public static void Drop(Vector3 pos, float fall, float groundY)
    {
        int i = Take(Kind.Drop, pos, new Vector3(0f, -fall, 0f), Width * (0.8f + Rnd * 0.5f), 6f);
        if (i < 0) return;
        Ds[i].Vel += Wind.At(pos, Time.time) * 3f;
        Ds[i].GroundY = groundY;
    }

    // A streak of wind racing low over the ground or the sea.
    public static void Streak(Vector3 pos, Vector3 vel, float life)
    {
        Take(Kind.Streak, pos, vel, Width * 0.8f, life);
    }

    static void Ring(Vector3 at, bool water) => Take(Kind.Ring, at + Vector3.up * 0.012f, Vector3.zero, water ? 0.05f : 0.035f, 0.3f);

    static void Bead(Vector3 at)
    {
        int i = Take(Kind.Bead, at + Vector3.up * 0.02f, new Vector3((Rnd - 0.5f) * 0.7f, 0.7f + Rnd * 0.7f, (Rnd - 0.5f) * 0.7f), Width * 0.7f, 0.45f);
        if (i >= 0) Ds[i].GroundY = at.y;
    }

    // Water running off an edge: a drop that falls down the cliff into the sea (or onto the ground below).
    public static void Trickle(Vector3 at, Vector3 vel, float groundY)
    {
        int i = Take(Kind.Trickle, at, vel, Width * (1.4f + Rnd * 0.5f), 3f);
        if (i >= 0) Ds[i].GroundY = groundY;
    }

    public static void Frame(float dt, float t)
    {
        if (_go == null || _alive == 0 && !_dirty) return;
        var cam = View.Cam;
        Vector3 camPos = cam != null ? (Vector3)cam.transform.position : Vector3.up * 30f;
        Tube.Light.Refresh();
        // Water lit by the sky from above and toward the camera.
        var sky = Tube.Light.Shade(Vector3.up) * 1.5f;
        var tint = new Color(Mathf.Min(1.2f, sky.r * 0.82f), Mathf.Min(1.2f, sky.g * 0.88f), Mathf.Min(1.2f, sky.b * 0.98f));
        for (int i = 0; i < Max; i++)
        {
            ref var d = ref Ds[i];
            if (d.Kind == Kind.None) continue;
            d.Age += dt;
            int b = i * 4;
            if (d.Age > d.Life) { Kill(i); continue; }
            switch (d.Kind)
            {
                case Kind.Drop:
                {
                    // Blown by the wind where it is now, with a little sway of its own.
                    var w = Wind.At(d.Pos, t) * 3f;
                    float k = Mathf.Min(1f, dt * 4f);
                    d.Vel.x += (w.x - d.Vel.x) * k + Mathf.Sin(d.Age * 7f + d.Wobble) * 0.25f * dt;
                    d.Vel.z += (w.z - d.Vel.z) * k + Mathf.Cos(d.Age * 6f + d.Wobble) * 0.25f * dt;
                    d.Pos += d.Vel * dt;
                    // Where it will land: looked up again when it is nearly down, the wind having carried it.
                    if (!d.Checked && d.Pos.y - d.GroundY < 1.2f)
                    {
                        d.Checked = true;
                        Ground.Height(d.Pos, out float gy, out _);
                        d.GroundY = gy;
                    }
                    if (d.Pos.y <= d.GroundY)
                    {
                        bool water = d.GroundY <= Ground.WaterLevel + 0.01f;
                        var at = new Vector3(d.Pos.x, d.GroundY, d.Pos.z);
                        Kill(i);
                        if (R.Next(3) == 0) Ring(at, water);
                        if (R.Next(16) == 0 && Free.Count > 100) Bead(at);
                        if (!water) Wet.Drop(at);
                        continue;
                    }
                    Streak(b, d.Pos, d.Vel, Blur, d.Size, camPos, tint, Cover);
                    continue;
                }
                case Kind.Streak:
                {
                    d.Pos += d.Vel * dt;
                    float k = d.Age / d.Life;
                    Streak(b, d.Pos, d.Vel, 0.06f, d.Size, camPos, tint, Cover * 0.7f * Mathf.Sin(k * Mathf.PI));
                    continue;
                }
                case Kind.Trickle:
                {
                    d.Vel += new Vector3(0f, -9.8f, 0f) * dt;
                    d.Pos += d.Vel * dt;
                    if (d.Pos.y < d.GroundY)
                    {
                        var at = new Vector3(d.Pos.x, d.GroundY, d.Pos.z);
                        Kill(i);
                        if (R.Next(2) == 0) Ring(at, true);
                        continue;
                    }
                    Streak(b, d.Pos, d.Vel, 0.09f, d.Size, camPos, tint, Cover * 1.45f);
                    continue;
                }
                case Kind.Bead:
                {
                    d.Vel += new Vector3(0f, -9.8f, 0f) * dt;
                    d.Pos += d.Vel * dt;
                    if (d.Pos.y < d.GroundY) { Kill(i); continue; }
                    Streak(b, d.Pos, d.Vel, 0.03f, d.Size, camPos, tint, Cover * 1.2f);
                    continue;
                }
                case Kind.Ring:
                {
                    // A flat ring of water opening where the drop hit: a pale card that grows and fades.
                    float k = d.Age / d.Life, s = d.Size * (0.4f + k * 1.6f);
                    float a = Cover * 1.3f * (1f - k);
                    V[b] = d.Pos + new Vector3(-s, 0f, 0f); V[b + 1] = d.Pos + new Vector3(0f, 0f, s);
                    V[b + 2] = d.Pos + new Vector3(s, 0f, 0f); V[b + 3] = d.Pos + new Vector3(0f, 0f, -s);
                    var c = Col(tint, a);
                    C[b] = C[b + 1] = C[b + 2] = C[b + 3] = c;
                    continue;
                }
            }
        }
        Tube.Copy(V, _gv); Tube.Copy(C, _gc);
        _mesh.vertices = _gv; _mesh.colors = _gc;
        _dirty = _alive > 0;
    }

    static bool _dirty;

    // A streak from where the drop was a moment ago to where it is, facing the camera: clearest at the drop, fading
    // along the tail, and fading out close to the camera.
    static void Streak(int b, Vector3 pos, Vector3 vel, float blur, float width, Vector3 camPos, Color tint, float cover)
    {
        var tail = pos - vel * blur;
        var along = pos - tail;
        var toCam = camPos - pos;
        float dist = toCam.magnitude;
        // Never thinner on the screen than about a pixel: far drops are drawn a little wider (and so as faint as before).
        float w = Mathf.Max(width, dist * Far);
        cover *= width / w * 0.6f + 0.4f;
        var side = Vector3.Cross(along, toCam).normalized * w;
        V[b] = tail - side; V[b + 1] = tail + side; V[b + 2] = pos + side; V[b + 3] = pos - side;
        float near = Mathf.SmoothStep(0f, 1f, Mathf.Clamp01((dist - 1.5f) / NearFade));
        var head = Col(tint, cover * near);
        var tailC = Col(tint, cover * near * 0.15f);
        C[b] = C[b + 1] = tailC; C[b + 2] = C[b + 3] = head;
    }

    // For the see-through shader: a cover of o is sqrt(o) in colour and alpha alike (see Tube).
    static Color Col(Color tint, float cover)
    {
        float a = Mathf.Sqrt(Mathf.Clamp01(cover));
        return new Color(tint.r * a, tint.g * a, tint.b * a, a);
    }

    static void Kill(int i)
    {
        Ds[i].Kind = Kind.None;
        int b = i * 4;
        V[b] = V[b + 1] = V[b + 2] = V[b + 3] = Away;
        Free.Push(i);
        _alive--;
    }

    public static void Clear()
    {
        if (_go != null) Object.Destroy(_go);
        if (_mesh != null) Object.Destroy(_mesh);
        _go = null; _mesh = null;
        _alive = 0;
    }
}
