using System;
using System.Collections.Generic;
using DiceKingdoms.Interface;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.HighDefinition;
using Object = UnityEngine.Object;

namespace Weather;

// A strong storm may drop a tornado onto the land or a waterspout onto the sea, right under itself. It is one funnel of
// cloud from the ground up: it comes down out of a slowly wheeling collar of cloud, thin at the foot and opening into
// the collar like a trumpet, bowing and turning, banded with the spiral of its spin. From high up, where the game draws
// the storm's cloud, the funnel reaches all the way up into it. It stands in its own murk of dust (or spray, or snow),
// small lightning flickers in it, the debris it lifts is of the ground it crosses, and it leaves a track behind: torn
// turf and litter on the land, a wake of foam on the sea. It wanders with its storm for half a minute to a minute and
// ropes out. Nothing is harmed.
internal static class Twister
{
    public static bool Active { get; private set; }
    public static Vector3 Base { get; private set; }
    public static float Top { get; private set; } = 9f;          // how high debris climbs before it is flung out
    public static float Width { get; private set; } = 1f;
    public static float Life01 { get; private set; }
    static bool _sea, _snow;
    static float _start, _life = 35f, _carry, _skirt, _track, _nextZap, _phase, _height = 13f;
    static Vector3 _offset, _lastTrack;
    static Cell _cell;
    static readonly System.Random R = new();
    public static string Info = "";

    // The funnel: one mesh, rebuilt each frame.
    const int Sides = 16, Rings = 64;
    static GameObject _funnelGo;
    static Mesh _funnel;
    static MaterialPropertyBlock _block;
    static readonly UnityEngine.Vector3[] FunnelV = new UnityEngine.Vector3[Sides * (Rings - 1) * 4];
    static readonly UnityEngine.Vector3[] FunnelN = new UnityEngine.Vector3[Sides * (Rings - 1) * 4];
    static readonly Vector3[] Centres = new Vector3[Rings];
    static readonly float[] Radii = new float[Rings];
    static float _bottomY, _topY;
    static Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppStructArray<UnityEngine.Vector3> _gv, _gn;

    // The collar of cloud it hangs from, and the murk.
    static GameObject _collarGo;
    static readonly List<(Transform T, float Angle, float Radius, float Height, float Size)> Collar = new();
    static LocalVolumetricFog _dust, _sleeve;

    static float Rnd => (float)R.NextDouble();

    static Vector3? _pin;
    public static void Test(Vector3 at, bool sea, bool still = false)
    {
        _pin = still ? at : null;
        // A grown storm right here, which drops its twister a second later.
        Thunder.Test(at, true, 150f, 3, 45f, true);
    }

    public static void Begin(Cell cell, Vector3 at, float life)
    {
        Clear();
        _cell = cell;
        Ground.Height(at, out float gy, out var grid);
        _sea = gy <= Ground.WaterLevel + 0.01f;
        _snow = grid != null && Ground.IsSnow(grid);
        Base = new Vector3(at.x, gy, at.z);
        _lastTrack = Base;
        _offset = at - cell.Centre(Time.time);
        _start = Time.time;
        _life = life;
        _phase = Rnd * 10f;
        _height = 13f;
        Active = true;
        Info = "one funnel";
        Plugin.L.LogInfo($"A {(_sea ? "waterspout" : "tornado")} at {Base.x:0},{Base.z:0} for {life:0} s.");
    }

    // Where the funnel's middle is at a height above its foot (debris circles round this).
    public static Vector3 CentreAt(float h)
    {
        float span = _topY - _bottomY;
        if (!Active || span < 0.1f) return Base + Vector3.up * h;
        float f = Mathf.Clamp01((Base.y + h - _bottomY) / span) * (Rings - 1);
        int j = Mathf.Min((int)f, Rings - 2);
        var c = Vector3.Lerp(Centres[j], Centres[j + 1], f - j);
        return new Vector3(c.x, Base.y + h, c.z);
    }

    public static void Frame(float dt, float t)
    {
        Publish();
        if (!Plugin.Twisters.Value) { if (Active) Clear(); return; }
        if (!Active) return;
        float age = t - _start;
        if (age > _life + 4f) { Clear(); return; }
        // It wanders with its storm, weaving.
        var cellNow = _cell != null ? _cell.Centre(t) : Base;
        var vel = _cell != null ? _cell.Vel : Wind.Dir * 0.4f;
        var side = new Vector3(-vel.z, 0f, vel.x).normalized;
        _offset += side * (Mathf.Sin(age * 0.35f + _phase) * 0.5f * dt) + vel.normalized * (Mathf.Sin(age * 0.21f) * 0.25f * dt);
        var p = _pin ?? cellNow + _offset;
        Ground.Height(p, out float gy, out var grid);
        bool sea = gy <= Ground.WaterLevel + 0.01f;
        _snow = grid != null && Ground.IsSnow(grid);
        Base = new Vector3(p.x, Mathf.Lerp(Base.y, gy, dt * 3f), p.z);
        // Comes down out of its collar, holds, ropes out.
        float life = Mathf.Clamp01(age / 5f) * Mathf.Clamp01((_life - age + 4f) / 6f);
        Life01 = Mathf.Clamp01(age / 4f) * Mathf.Clamp01((_life - age) / 5f);
        Width = 0.5f + Life01 * 0.6f;
        Top = Mathf.Min(10f, _height * 0.8f);
        Plugin.Try("twister funnel", () => Funnel(t, dt, life, cellNow, sea));
        Plugin.Try("twister collar", () => CollarCloud(t, life));
        Plugin.Try("twister murk", () => Murk(Life01, sea));
        bool touching = Life01 > 0.15f;
        if (touching) Track(sea);
        if (age > _life || !View.Visible(Base + Vector3.up * 6f, 14f)) return;
        // Small lightning inside the funnel.
        if (Plugin.Lightning.Value && Life01 > 0.5f && t > _nextZap)
        {
            _nextZap = t + 0.7f + Rnd * 1.7f;
            var a = CentreAt(_height * (0.35f + Rnd * 0.4f));
            var b = a + new Vector3((Rnd - 0.5f) * 2f, 2f + Rnd * 4f, (Rnd - 0.5f) * 2f);
            Storm.MiniBolt(a, b);
        }
        if (!touching) return;
        // Debris (or spray) climbing round the funnel.
        _carry += Life01 * (sea || _snow ? 34f : 26f) * dt;
        int n = (int)_carry;
        _carry -= n;
        for (int i = 0; i < n; i++)
        {
            float h = Rnd * Top * 0.2f;
            float size = sea ? 0.06f + Rnd * 0.06f : 0.04f + Rnd * 0.05f;
            Bits.Orbit(Rnd * Mathf.PI * 2f, h, 0.35f + Rnd * 1.4f, 5f + Rnd * 4f, 1.6f + Rnd * 2.2f, Debris(sea), size);
        }
        // The skirt where it touches down: what it tears up is of the ground it crosses.
        _skirt += Life01 * 40f * dt;
        int k = (int)_skirt;
        _skirt -= k;
        for (int i = 0; i < k; i++)
        {
            float a = Rnd * Mathf.PI * 2f;
            var dir = new Vector3(Mathf.Cos(a), 0f, Mathf.Sin(a));
            var at = Base + dir * (0.3f + Rnd * 0.7f) + Vector3.up * 0.05f;
            var v = new Vector3(-dir.z, 0f, dir.x) * 3.5f + dir * 1.5f + Vector3.up * (1f + Rnd * 2f);
            if (sea) Bits.Spray(at, v, 0.05f + Rnd * 0.05f);
            else Bits.Chip(at, v, Debris(false), 0.03f + Rnd * 0.03f, 1.5f);
        }
    }

    // What it leaves behind on its way: torn turf and litter (or trampled snow) on the land, a wake of foam on the sea.
    static void Track(bool sea)
    {
        var d = Base - _lastTrack; d.y = 0f;
        _track += d.magnitude * 22f;
        _lastTrack = Base;
        int n = (int)_track;
        _track -= n;
        if (n > 12) n = 12;
        for (int i = 0; i < n; i++)
        {
            float a = Rnd * Mathf.PI * 2f, r = Mathf.Sqrt(Rnd) * 0.9f * Width;
            var at = Base + new Vector3(Mathf.Cos(a) * r, 0f, Mathf.Sin(a) * r);
            if (sea) Bits.Foam(new Vector3(at.x, Ground.WaterLevel + 0.02f, at.z), 0.08f + Rnd * 0.1f, 14f + Rnd * 8f);
            else
            {
                Ground.Height(at, out float gy, out _);
                if (gy <= Ground.WaterLevel + 0.01f) continue;
                Bits.Litter(new Vector3(at.x, gy + 0.012f, at.z), Track(), 0.035f + Rnd * 0.05f, 25f + Rnd * 15f);
            }
        }
    }

    static byte Track() => _snow ? (R.Next(3) == 0 ? Cells.BrownDark : Cells.SnowShade) : R.Next(3) == 0 ? Cells.SummerDark : R.Next(2) == 0 ? Cells.BrownLight : Cells.BrownDark;

    static byte Debris(bool sea)
    {
        if (sea) return Cells.White;
        if (_snow) return R.Next(3) == 0 ? Cells.SnowShade : Cells.Snow;
        return R.Next(5) == 0 ? Cells.SummerDark : R.Next(2) == 0 ? Cells.BrownLight : Cells.BrownDark;
    }

    // Pale like the game's own tornado; a touch of the dust it raises on the land.
    static Color Tint(bool sea) => sea ? new Color(0.84f, 0.9f, 0.96f, 1f) : _snow ? new Color(0.88f, 0.9f, 0.93f, 1f) : new Color(0.74f, 0.74f, 0.75f, 1f);

    // ---- the funnel ----

    static void Funnel(float t, float dt, float life, Vector3 cellNow, bool sea)
    {
        if (_funnelGo == null)
        {
            var paper = Ground.Paper();
            if (paper == null) return;
            _funnelGo = new GameObject("dice-weather-twister");
            Object.DontDestroyOnLoad(_funnelGo);
            _funnelGo.layer = Ground.Layer();
            _funnel = new Mesh { name = "dice-weather-twister" };
            _funnel.MarkDynamic();
            _funnelGo.AddComponent<MeshFilter>().sharedMesh = _funnel;
            var mr = _funnelGo.AddComponent<MeshRenderer>();
            mr.sharedMaterial = paper;
            mr.shadowCastingMode = ShadowCastingMode.On;
            _block = new MaterialPropertyBlock();
            _block.SetTexture(Shader.PropertyToID("_ColorPalette"), Bits.White());
            int nv = FunnelV.Length;
            _gv = new Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppStructArray<UnityEngine.Vector3>(nv);
            _gn = new Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppStructArray<UnityEngine.Vector3>(nv);
            var uv = new Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppStructArray<UnityEngine.Vector2>(nv);
            var w = Cells.Uv(Cells.White);
            for (int i = 0; i < nv; i++) uv[i] = w;
            var tris = new int[Sides * (Rings - 1) * 12];
            for (int q = 0; q < Sides * (Rings - 1); q++)
            {
                int b = q * 4, o = q * 12;
                tris[o] = b; tris[o + 1] = b + 1; tris[o + 2] = b + 2; tris[o + 3] = b; tris[o + 4] = b + 2; tris[o + 5] = b + 3;
                tris[o + 6] = b; tris[o + 7] = b + 2; tris[o + 8] = b + 1; tris[o + 9] = b; tris[o + 10] = b + 3; tris[o + 11] = b + 2;
            }
            _funnel.vertices = _gv; _funnel.normals = _gn; _funnel.uv = uv;
            _funnel.triangles = new Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppStructArray<int>(tris);
            _funnel.bounds = new Bounds(UnityEngine.Vector3.zero, UnityEngine.Vector3.one * 5000f);
        }
        _block.SetColor(Shader.PropertyToID("_ColorTint"), Tint(sea));
        _funnelGo.GetComponent<MeshRenderer>().SetPropertyBlock(_block);
        // How tall: up to its own collar of cloud low over the ground; from high up, where the game draws the storm's
        // cloud, all the way into it, so the two are one.
        var cam = View.Cam;
        float camY = cam != null ? ((Vector3)cam.transform.position).y : 30f;
        float cloudSeen = _cell != null && Plugin.Clouds.Value ? Thunder.Fade(camY, Thunder.CloudBase + 2f) : 0f;
        _height = Mathf.MoveTowards(_height, Mathf.Lerp(13f, Thunder.CloudBase - Base.y - 1f, cloudSeen), dt * 25f);
        float H = _height;
        // Born from the top: the tip comes down to the ground; at its end it thins to a rope and lifts away.
        float down = Mathf.SmoothStep(0f, 1f, life);
        var bottom = Base + Vector3.up * (H * 0.8f * (1f - down));
        var top = new Vector3(Mathf.Lerp(Base.x, cellNow.x, 0.3f), Base.y + H, Mathf.Lerp(Base.z, cellNow.z, 0.3f));
        var flat = top - Base; flat.y = 0f;
        if (flat.magnitude > H * 0.35f) top = Base + flat.normalized * (H * 0.35f) + Vector3.up * H;
        var axis = top - bottom;
        var s1 = Vector3.Cross(axis, Vector3.up).normalized;
        var s2 = Vector3.Cross(axis, s1).normalized;
        float bow = H * 0.07f * Mathf.Sin(t * 0.4f + _phase), bow2 = H * 0.035f * Mathf.Sin(t * 0.27f + _phase * 2f);
        float neck = (0.2f + 0.1f * Width) * Mathf.Lerp(0.3f, 1f, life);
        float crown = Mathf.Lerp(2.5f, 4.5f, cloudSeen) * Mathf.Lerp(0.45f, 1f, life);
        float skirt = 0.35f * Width * down;
        float spin = t * 2.6f;
        for (int j = 0; j < Rings; j++)
        {
            float f = j / (float)(Rings - 1);
            Centres[j] = bottom + axis * f + s1 * (Mathf.Sin(f * Mathf.PI) * bow) + s2 * (Mathf.Sin(f * Mathf.PI * 2f + t * 0.7f) * bow2 * f);
            // A funnel opening steadily from a thin foot into the collar; the foot flares out into the dust it raises,
            // and slow bulges climb it.
            float r = Mathf.Lerp(neck, crown, Mathf.Pow(f, 1.45f)) + skirt * Mathf.Pow(Mathf.Clamp01(1f - f / 0.05f), 2f);
            Radii[j] = r * (1f + 0.07f * Mathf.Sin(f * 11f - t * 3.1f));
        }
        // The thread of its spin: a spiral ridge winding up it, like the game's own tornado, turning as it climbs.
        float bands = Mathf.Max(7f, H * 0.6f);
        _bottomY = bottom.y; _topY = top.y;
        int k = 0;
        for (int j = 0; j < Rings - 1; j++)
            for (int s = 0; s < Sides; s++)
            {
                float u0 = s / (float)Sides, u1 = (s + 1) / (float)Sides;
                float f0 = j / (float)(Rings - 1), f1 = (j + 1) / (float)(Rings - 1);
                float a0 = u0 * Mathf.PI * 2f + spin, a1 = u1 * Mathf.PI * 2f + spin;
                float r00 = Radii[j] * Thread(f0 * bands + u0 - t * 1.7f), r01 = Radii[j] * Thread(f0 * bands + u1 - t * 1.7f);
                float r10 = Radii[j + 1] * Thread(f1 * bands + u0 - t * 1.7f), r11 = Radii[j + 1] * Thread(f1 * bands + u1 - t * 1.7f);
                var p0 = Centres[j] + (s1 * Mathf.Cos(a0) + s2 * Mathf.Sin(a0)) * r00;
                var p1 = Centres[j] + (s1 * Mathf.Cos(a1) + s2 * Mathf.Sin(a1)) * r01;
                var p2 = Centres[j + 1] + (s1 * Mathf.Cos(a1) + s2 * Mathf.Sin(a1)) * r11;
                var p3 = Centres[j + 1] + (s1 * Mathf.Cos(a0) + s2 * Mathf.Sin(a0)) * r10;
                var n = Vector3.Cross(p1 - p0, p3 - p0).normalized;
                if (Vector3.Dot(n, p0 - Centres[j]) < 0f) n = -n;
                FunnelV[k] = p0; FunnelV[k + 1] = p1; FunnelV[k + 2] = p2; FunnelV[k + 3] = p3;
                FunnelN[k] = FunnelN[k + 1] = FunnelN[k + 2] = FunnelN[k + 3] = n;
                k += 4;
            }
        Copy(FunnelV, _gv);
        Copy(FunnelN, _gn);
        _funnel.vertices = _gv;
        _funnel.normals = _gn;
    }

    // The ridge's profile across one turn of the thread: a ledge standing out, sloping back in to the next.
    static float Thread(float x)
    {
        float k = x - Mathf.Floor(x);
        return 1f + 0.26f * (k < 0.18f ? k / 0.18f : 1f - (k - 0.18f) / 0.82f);
    }

    static unsafe void Copy(UnityEngine.Vector3[] from, Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppStructArray<UnityEngine.Vector3> to)
    {
        fixed (UnityEngine.Vector3* src = from) Buffer.MemoryCopy(src, (void*)(to.Pointer + 4 * IntPtr.Size), from.Length * 12L, from.Length * 12L);
    }

    // ---- the collar of cloud ----

    static void CollarCloud(float t, float life)
    {
        if (Thunder.PuffMesh == null || _funnelGo == null) return;
        if (_collarGo == null)
        {
            _collarGo = new GameObject("dice-weather-twister-collar");
            Object.DontDestroyOnLoad(_collarGo);
            var paper = Ground.Paper();
            for (int i = 0; i < 12; i++)
            {
                var go = new GameObject("puff");
                go.transform.SetParent(_collarGo.transform, false);
                go.layer = Ground.Layer();
                go.AddComponent<MeshFilter>().sharedMesh = Thunder.PuffMesh;
                var mr = go.AddComponent<MeshRenderer>();
                mr.sharedMaterial = paper;
                mr.shadowCastingMode = ShadowCastingMode.On;
                Collar.Add((go.transform, i / 12f * Mathf.PI * 2f + Rnd * 0.4f, 0.6f + Rnd * 0.5f, -0.25f + Rnd * 0.5f, 0.55f + Rnd * 0.45f));
            }
        }
        // The same paper and colour as the funnel, so it reads as one thing.
        foreach (var (tr, _, _, _, _) in Collar) tr.GetComponent<MeshRenderer>().SetPropertyBlock(_block);
        float crown = Radii[Rings - 1];
        _collarGo.transform.position = Centres[Rings - 1];
        float turn = t * 0.5f;
        foreach (var (tr, angle, radius, height, size) in Collar)
        {
            float a = angle + turn;
            float d = crown * (0.7f + radius * 0.9f);
            tr.localPosition = new Vector3(Mathf.Cos(a) * d, height * crown * 0.6f + crown * 0.15f, Mathf.Sin(a) * d);
            tr.localRotation = Quaternion.AngleAxis(-a * Mathf.Rad2Deg, Vector3.up);
            float sc = crown * size * 1.6f * Mathf.Lerp(0.4f, 1f, life);
            tr.localScale = new Vector3(sc, sc * 0.55f, sc);
        }
    }

    // ---- the murk: dust or spray around its foot, a misty sleeve up the funnel ----

    static LocalVolumetricFog Volume(string name)
    {
        var go = new GameObject(name);
        go.SetActive(false);
        Object.DontDestroyOnLoad(go);
        var f = go.AddComponent<LocalVolumetricFog>();
        var p = f.parameters;
        p.volumeMask = null;
        p.invertFade = false;
        p.distanceFadeStart = 9000f;
        p.distanceFadeEnd = 10000f;
        p.meanFreePath = 9999f;
        f.parameters = p;
        return f;
    }

    public static bool NoMurk;
    static void Murk(float life, bool sea)
    {
        if (!Haze.VolumetricsOn) return;
        if (NoMurk) { if (_dust != null) _dust.gameObject.SetActive(false); if (_sleeve != null) _sleeve.gameObject.SetActive(false); return; }
        _dust ??= Volume("dice-weather-twister-dust");
        _sleeve ??= Volume("dice-weather-twister-sleeve");
        var colour = sea ? new Color(0.88f, 0.92f, 0.96f) : _snow ? new Color(0.92f, 0.94f, 0.97f) : new Color(0.64f, 0.55f, 0.45f);
        var p = _dust.parameters;
        p.albedo = colour;
        p.size = new Vector3(9f, 7f, 9f);
        p.positiveFade = new Vector3(0.45f, 0.6f, 0.45f);
        p.negativeFade = new Vector3(0.45f, 0.05f, 0.45f);
        p.meanFreePath = 1f / Mathf.Lerp(1f / 300f, 1f / 10f, life);
        _dust.parameters = p;
        _dust.transform.position = Base + Vector3.up * 3f;
        if (!_dust.gameObject.activeSelf) _dust.gameObject.SetActive(true);
        var q = _sleeve.parameters;
        q.albedo = sea ? new Color(0.82f, 0.87f, 0.93f) : new Color(0.7f, 0.7f, 0.72f);
        q.size = new Vector3(6f, 30f, 6f);
        q.positiveFade = new Vector3(0.5f, 0.4f, 0.5f);
        q.negativeFade = new Vector3(0.5f, 0.1f, 0.5f);
        q.meanFreePath = 1f / Mathf.Lerp(1f / 400f, 1f / 45f, life);
        _sleeve.parameters = q;
        _sleeve.transform.position = CentreAt(Mathf.Min(15f, _height * 0.5f));
        if (!_sleeve.gameObject.activeSelf) _sleeve.gameObject.SetActive(true);
    }

    public static string Describe() => Active ? $"twister at {Base.x:0.0},{Base.z:0.0} height {_height:0.0} from {_bottomY:0.0} to {_topY:0.0}, neck {Radii[0]:0.00} crown {Radii[Rings - 1]:0.00}, life {Life01:0.00}, top centre {Centres[Rings - 1].x:0.0},{Centres[Rings - 1].z:0.0}" : "no twister";

    // ---- for other mods ----

    // What Dice Seasons reads (without depending on this mod): where the twister is and how strong, and the wind.
    static void Publish()
    {
        var s = Api.State;
        s[0] = Active && Plugin.Twisters.Value ? 1f : 0f;
        s[1] = Base.x; s[2] = Base.y; s[3] = Base.z;
        s[4] = 2.2f * Width;
        s[5] = Life01;
        var gust = Wind.At(View.Focus, Time.time) * (1f + 2.5f * Sky.StormLevel);
        s[6] = gust.x; s[7] = gust.z;
        s[8] = Sky.StormLevel;
        s[9] = Sky.RainLevel;
        s[10] += 1f;
    }

    public static void Clear()
    {
        Active = false;
        Life01 = 0f;
        _cell = null;
        if (_funnelGo != null) Object.Destroy(_funnelGo);
        if (_funnel != null) Object.Destroy(_funnel);
        _funnelGo = null; _funnel = null;
        if (_collarGo != null) Object.Destroy(_collarGo);
        _collarGo = null;
        Collar.Clear();
        if (_dust != null) Object.Destroy(_dust.gameObject);
        if (_sleeve != null) Object.Destroy(_sleeve.gameObject);
        _dust = null; _sleeve = null;
        Api.State[0] = 0f;
    }
}

// For other mods (Dice Seasons): the weather near the view, read through reflection once and then straight from this
// array. 0 a twister is on (1/0); 1-3 where it touches down; 4 its radius; 5 its strength (0..1); 6-7 the wind at the
// view (units a second, x and z), storms included; 8 how stormy it is at the view (0..1); 9 how hard it rains there;
// 10 counts frames.
public static class Api
{
    public static readonly float[] State = new float[16];
}
