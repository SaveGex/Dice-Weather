using System;
using System.Collections.Generic;
using DiceKingdoms.Interface;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.HighDefinition;
using Object = UnityEngine.Object;

namespace Weather;

// A strong storm may drop a tornado onto the land or a waterspout onto the sea, right under itself. The bottom is the
// game's own tornado (its funnel, debris and smoke), silent so that nobody takes it for the disaster; above it a rope
// of cloud climbs, bowing and turning, all the way up into a slowly wheeling wall cloud under the storm, so from the
// usual camera height its top is lost above the picture. It stands in its own murk: dust (or spray, or snow) lit by
// the daylight and the flashes of small lightning inside the funnel, and the debris it lifts is of the ground it
// crosses. It wanders with its storm for half a minute to a minute and thins away. Nothing is harmed.
internal static class Twister
{
    public static bool Active { get; private set; }
    public static Vector3 Base { get; private set; }
    public static float Top { get; private set; } = 9f;
    public static float Width { get; private set; } = 1f;
    public static float Life01 { get; private set; }
    static bool _sea, _snow;
    static float _start, _life = 35f, _carry, _skirt, _nextZap, _nextMeasure, _phase;
    static Vector3 _offset;
    static Cell _cell;
    static readonly System.Random R = new();
    static GameObject _visual;
    static TornadoVisual _tv;
    static Renderer _funnel;
    static float _funnelR = 0.8f;
    static MaterialPropertyBlock _pale;
    public static string Info = "";

    // The rope of cloud above the game's funnel.
    const int Sides = 12, Rings = 18;
    static GameObject _ropeGo;
    static Mesh _rope;
    static MaterialPropertyBlock _ropeBlock;
    static Material _ropeMist;
    static readonly UnityEngine.Vector3[] RopeV = new UnityEngine.Vector3[Sides * (Rings - 1) * 4];
    static readonly UnityEngine.Vector3[] RopeN = new UnityEngine.Vector3[Sides * (Rings - 1) * 4];
    static Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppStructArray<UnityEngine.Vector3> _gv, _gn;

    // The wall cloud and the murk.
    static GameObject _wallGo;
    static readonly List<(Transform T, float Angle, float Radius, float Height, float Size)> Wall = new();
    static LocalVolumetricFog _dust, _sleeve;

    static float Rnd => (float)R.NextDouble();

    public static void Test(Vector3 at, bool sea)
    {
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
        _offset = at - cell.Centre(Time.time);
        _start = Time.time;
        _life = life;
        _phase = Rnd * 10f;
        Active = true;
        try { MakeVisual(); } catch (Exception e) { Info = e.Message; DropVisual(); }
        Plugin.L.LogInfo($"A {(_sea ? "waterspout" : "tornado")} at {Base.x:0},{Base.z:0} for {life:0} s ({Info}).");
    }

    static void MakeVisual()
    {
        DropVisual();
        TornadoVisual prefab = null;
        foreach (var t in Resources.FindObjectsOfTypeAll<TornadoVisual>()) if (!t.gameObject.scene.IsValid()) { prefab = t; break; }
        if (prefab == null) { Info = "no tornado prefab"; return; }
        _visual = Object.Instantiate(prefab.gameObject);
        _visual.name = "dice-weather-twister";
        Object.DontDestroyOnLoad(_visual);
        _visual.transform.position = Base;
        // Silent: it is weather, not the disaster.
        foreach (var a in _visual.GetComponentsInChildren<AudioSource>(true)) { a.mute = true; a.enabled = false; }
        _tv = _visual.GetComponent<TornadoVisual>();
        _visual.SetActive(true);
        if (_tv != null)
        {
            _tv.startTime = Time.time;
            _tv.duration = _life;
            _tv.dying = false;
        }
        // The funnel: the tallest of its meshes.
        float best = 0f;
        foreach (var r in _visual.GetComponentsInChildren<MeshRenderer>(true))
        {
            var mf = r.GetComponent<MeshFilter>();
            if (mf?.sharedMesh == null) continue;
            float h = mf.sharedMesh.bounds.size.y * r.transform.lossyScale.y;
            if (h > best) { best = h; _funnel = r; }
        }
        if (_sea)
        {
            // A waterspout: the funnel pale, like spray.
            _pale ??= new MaterialPropertyBlock();
            _pale.Clear();
            _pale.SetTexture(Shader.PropertyToID("_ColorPalette"), Bits.White());
            _pale.SetColor(Shader.PropertyToID("_ColorTint"), new Color(0.74f, 0.86f, 1f, 1f));
            foreach (var r in _visual.GetComponentsInChildren<MeshRenderer>(true)) r.SetPropertyBlock(_pale);
            // Its earthy debris is left out: over the sea our spray climbs it instead.
            var debris = _visual.transform.Find("Rotating Debris");
            if (debris != null) debris.gameObject.SetActive(false);
        }
        Info = $"game tornado, funnel '{_funnel?.name}', duration {_tv?.duration}";
    }

    static void DropVisual()
    {
        if (_visual != null) Object.Destroy(_visual);
        _visual = null; _tv = null; _funnel = null;
    }

    public static void Frame(float dt, float t)
    {
        Publish();
        if (!Plugin.Twisters.Value) { if (Active) Clear(); return; }
        if (!Active) return;
        float age = t - _start;
        if (age > _life + 3f) { Clear(); return; }
        // It wanders with its storm, weaving.
        var cellNow = _cell != null ? _cell.Centre(t) : Base;
        var vel = _cell != null ? _cell.Vel : Wind.Dir * 0.4f;
        var side = new Vector3(-vel.z, 0f, vel.x).normalized;
        _offset += side * (Mathf.Sin(age * 0.35f + _phase) * 0.5f * dt) + vel.normalized * (Mathf.Sin(age * 0.21f) * 0.25f * dt);
        var p = cellNow + _offset;
        Ground.Height(p, out float gy, out var grid);
        bool sea = gy <= Ground.WaterLevel + 0.01f;
        _snow = grid != null && Ground.IsSnow(grid);
        Base = new Vector3(p.x, Mathf.Lerp(Base.y, gy, dt * 3f), p.z);
        if (_visual != null) _visual.transform.position = Base;
        // Grows in, holds, thins out.
        float life = Mathf.Clamp01(age / 4f) * Mathf.Clamp01((_life - age) / 5f);
        Life01 = life;
        Width = 0.5f + life * 0.6f;
        if (_funnel != null && t > _nextMeasure)
        {
            _nextMeasure = t + 0.3f;
            var b = _funnel.bounds;
            if (b.size.y > 0.5f) { Top = b.max.y - Base.y; _funnelR = Mathf.Max(0.4f, b.extents.x * 0.75f); }
        }
        Plugin.Try("twister rope", () => Rope(t, life, cellNow));
        Plugin.Try("wall cloud", () => WallCloud(t, dt, life, cellNow));
        Plugin.Try("twister murk", () => Murk(life, sea));
        if (age > _life || !View.Visible(Base + Vector3.up * Top * 0.5f, Top + 6f)) return;
        // Small lightning inside the funnel.
        if (Plugin.Lightning.Value && life > 0.5f && t > _nextZap)
        {
            _nextZap = t + 0.7f + Rnd * 1.7f;
            var a = Base + new Vector3((Rnd - 0.5f) * 0.8f, Top * (0.5f + Rnd * 0.9f), (Rnd - 0.5f) * 0.8f);
            var b = a + new Vector3((Rnd - 0.5f) * 2.5f, 3f + Rnd * 6f, (Rnd - 0.5f) * 2.5f);
            Storm.MiniBolt(a, b);
        }
        // Our own funnel of bits only if the game's tornado could not be had; over the sea a few climbing sprays.
        _carry += life * (_visual == null ? 70f : sea || _snow ? 30f : 8f) * dt;
        int n = (int)_carry;
        _carry -= n;
        for (int i = 0; i < n; i++)
        {
            float h = Rnd * Top * 0.2f;
            float size = sea ? 0.06f + Rnd * 0.06f : 0.04f + Rnd * 0.05f;
            Bits.Orbit(Rnd * Mathf.PI * 2f, h, 0.35f + Rnd * 1.6f, 5f + Rnd * 4f, 1.6f + Rnd * 2.2f, Debris(sea), size);
        }
        // The skirt where it touches down: what it tears up is of the ground it crosses.
        _skirt += life * 34f * dt;
        int k = (int)_skirt;
        _skirt -= k;
        for (int i = 0; i < k; i++)
        {
            float a = Rnd * Mathf.PI * 2f;
            var dir = new Vector3(Mathf.Cos(a), 0f, Mathf.Sin(a));
            var at = Base + dir * (0.3f + Rnd * 0.6f) + Vector3.up * 0.05f;
            var v = new Vector3(-dir.z, 0f, dir.x) * 3.5f + dir * 1.5f + Vector3.up * (1f + Rnd * 2f);
            if (sea) Bits.Spray(at, v, 0.05f + Rnd * 0.05f);
            else Bits.Chip(at, v, Debris(false), 0.03f + Rnd * 0.03f, 1.5f);
        }
    }

    static byte Debris(bool sea)
    {
        if (sea) return Cells.White;
        if (_snow) return R.Next(3) == 0 ? Cells.SnowShade : Cells.Snow;
        return R.Next(5) == 0 ? Cells.SummerDark : R.Next(2) == 0 ? Cells.BrownLight : Cells.BrownDark;
    }

    // ---- the rope ----

    static void Rope(float t, float life, Vector3 cellNow)
    {
        if (_ropeGo == null)
        {
            var paper = Ground.Paper();
            if (paper == null) return;
            _ropeGo = new GameObject("dice-weather-twister-rope");
            Object.DontDestroyOnLoad(_ropeGo);
            _ropeGo.layer = Ground.Layer();
            _rope = new Mesh { name = "dice-weather-twister-rope" };
            _rope.MarkDynamic();
            _ropeGo.AddComponent<MeshFilter>().sharedMesh = _rope;
            var mr = _ropeGo.AddComponent<MeshRenderer>();
            // Misty and see-through, the way a funnel of cloud is; the paper if the game cannot draw that.
            var mist = _sea ? new Color(0.8f, 0.87f, 0.95f, 0.55f) : _snow ? new Color(0.85f, 0.87f, 0.9f, 0.6f) : new Color(0.62f, 0.6f, 0.58f, 0.62f);
            _ropeMist = Water.Mist(mist, 0.25f);
            mr.sharedMaterial = _ropeMist ?? paper;
            mr.shadowCastingMode = ShadowCastingMode.Off;
            _ropeBlock = new MaterialPropertyBlock();
            if (_ropeMist == null) { _ropeBlock.SetTexture(Shader.PropertyToID("_ColorPalette"), Bits.White()); mr.SetPropertyBlock(_ropeBlock); }
            int nv = RopeV.Length;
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
            _rope.vertices = _gv; _rope.normals = _gn; _rope.uv = uv;
            _rope.triangles = new Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppStructArray<int>(tris);
            _rope.bounds = new Bounds(UnityEngine.Vector3.zero, UnityEngine.Vector3.one * 5000f);
        }
        if (_ropeMist == null)
        {
            var colour = _sea ? new Color(0.76f, 0.85f, 0.95f, 1f) : _snow ? new Color(0.8f, 0.82f, 0.86f, 1f) : new Color(0.6f, 0.58f, 0.56f, 1f);
            _ropeBlock.SetColor(Shader.PropertyToID("_ColorTint"), colour);
            _ropeGo.GetComponent<MeshRenderer>().SetPropertyBlock(_ropeBlock);
        }
        // From inside the top of the game's funnel up into the wall cloud under the storm, leaning toward it.
        var bottom = Base + Vector3.up * (Top * 0.85f);
        var top = new Vector3(Mathf.Lerp(Base.x, cellNow.x, 0.5f), Thunder.CloudBase - 2f, Mathf.Lerp(Base.z, cellNow.z, 0.5f));
        var axis = top - bottom;
        var side = Vector3.Cross(axis, Vector3.up).normalized;
        var side2 = Vector3.Cross(axis, side).normalized;
        float bow = 2.5f * Mathf.Sin(t * 0.4f + _phase), bow2 = 1.2f * Mathf.Sin(t * 0.27f + _phase * 2f);
        float r0 = _funnelR * Mathf.Max(0.3f, life), r1 = 2.6f * (0.4f + 0.6f * life);
        float spin = t * 2.2f;
        var centres = new Vector3[Rings];
        var radii = new float[Rings];
        for (int j = 0; j < Rings; j++)
        {
            float f = j / (float)(Rings - 1);
            centres[j] = bottom + axis * f + side * (Mathf.Sin(f * Mathf.PI) * bow) + side2 * (Mathf.Sin(f * Mathf.PI * 2f + t * 0.7f) * bow2 * f);
            // Ragged: bulges that climb the rope as it turns.
            radii[j] = Mathf.Lerp(r0, r1, Mathf.Pow(f, 3.2f)) * (1f + 0.1f * Mathf.Sin(f * 9f + t * 3f) + 0.12f * Mathf.Sin(j * 2.1f - t * 4f));
        }
        int k = 0;
        for (int j = 0; j < Rings - 1; j++)
            for (int s = 0; s < Sides; s++)
            {
                // Spiral bands turning upward: every other band's faces tilt a little, so the light picks out the spin.
                float a0 = (s / (float)Sides) * Mathf.PI * 2f + spin + j * 0.35f, a1 = ((s + 1) / (float)Sides) * Mathf.PI * 2f + spin + j * 0.35f;
                float a2 = a0 + 0.35f, a3 = a1 + 0.35f;
                var p0 = centres[j] + (side * Mathf.Cos(a0) + side2 * Mathf.Sin(a0)) * radii[j];
                var p1 = centres[j] + (side * Mathf.Cos(a1) + side2 * Mathf.Sin(a1)) * radii[j];
                var p2 = centres[j + 1] + (side * Mathf.Cos(a3) + side2 * Mathf.Sin(a3)) * radii[j + 1];
                var p3 = centres[j + 1] + (side * Mathf.Cos(a2) + side2 * Mathf.Sin(a2)) * radii[j + 1];
                var n = Vector3.Cross(p1 - p0, p3 - p0).normalized;
                if (Vector3.Dot(n, p0 - centres[j]) < 0f) n = -n;
                bool band = ((s + j) & 1) == 0;
                if (band) n = (n + Vector3.up * 0.45f).normalized;
                RopeV[k] = p0; RopeV[k + 1] = p1; RopeV[k + 2] = p2; RopeV[k + 3] = p3;
                RopeN[k] = RopeN[k + 1] = RopeN[k + 2] = RopeN[k + 3] = n;
                k += 4;
            }
        Copy(RopeV, _gv);
        Copy(RopeN, _gn);
        _rope.vertices = _gv;
        _rope.normals = _gn;
    }

    static unsafe void Copy(UnityEngine.Vector3[] from, Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppStructArray<UnityEngine.Vector3> to)
    {
        fixed (UnityEngine.Vector3* src = from) Buffer.MemoryCopy(src, (void*)(to.Pointer + 4 * IntPtr.Size), from.Length * 12L, from.Length * 12L);
    }

    // ---- the wall cloud ----

    static void WallCloud(float t, float dt, float life, Vector3 cellNow)
    {
        var cam = View.Cam;
        float camY = cam != null ? ((Vector3)cam.transform.position).y : 50f;
        if (_cell == null || camY < Thunder.CloudBase - 2f || Thunder.PuffMesh == null)
        {
            if (_wallGo != null && _wallGo.activeSelf) _wallGo.SetActive(false);
            return;
        }
        if (_wallGo == null)
        {
            var mat = Thunder.CloudMaterial(_cell);
            if (mat == null) return;
            _wallGo = new GameObject("dice-weather-wall-cloud");
            Object.DontDestroyOnLoad(_wallGo);
            for (int i = 0; i < 10; i++)
            {
                var go = new GameObject("puff");
                go.transform.SetParent(_wallGo.transform, false);
                go.AddComponent<MeshFilter>().sharedMesh = Thunder.PuffMesh;
                var mr = go.AddComponent<MeshRenderer>();
                mr.sharedMaterial = mat;
                mr.shadowCastingMode = ShadowCastingMode.Off;
                Wall.Add((go.transform, i / 10f * Mathf.PI * 2f, 3f + Rnd * 5f, -4f + Rnd * 4f, 4f + Rnd * 3f));
            }
        }
        if (!_wallGo.activeSelf) _wallGo.SetActive(true);
        var centre = new Vector3(Mathf.Lerp(Base.x, cellNow.x, 0.5f), Thunder.CloudBase, Mathf.Lerp(Base.z, cellNow.z, 0.5f));
        _wallGo.transform.position = centre;
        float turn = t * 0.25f;
        foreach (var (tr, angle, radius, height, size) in Wall)
        {
            float a = angle + turn;
            tr.localPosition = new Vector3(Mathf.Cos(a) * radius, height, Mathf.Sin(a) * radius);
            tr.localRotation = Quaternion.AngleAxis(-a * Mathf.Rad2Deg, Vector3.up);
            float s = size * life * Thunder.Fade(camY, centre.y + height + size * 0.4f);
            tr.localScale = new Vector3(s, s * 0.6f, s);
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

    static void Murk(float life, bool sea)
    {
        if (!Haze.VolumetricsOn) return;
        _dust ??= Volume("dice-weather-twister-dust");
        _sleeve ??= Volume("dice-weather-twister-sleeve");
        var colour = sea ? new Color(0.88f, 0.92f, 0.96f) : _snow ? new Color(0.92f, 0.94f, 0.97f) : new Color(0.64f, 0.55f, 0.45f);
        var p = _dust.parameters;
        p.albedo = colour;
        p.size = new Vector3(9f, 7f, 9f);
        p.positiveFade = new Vector3(0.45f, 0.6f, 0.45f);
        p.negativeFade = new Vector3(0.45f, 0.05f, 0.45f);
        p.meanFreePath = 1f / Mathf.Lerp(1f / 300f, 1f / 4f, life);
        _dust.parameters = p;
        _dust.transform.position = Base + Vector3.up * 3f;
        if (!_dust.gameObject.activeSelf) _dust.gameObject.SetActive(true);
        var q = _sleeve.parameters;
        q.albedo = sea ? new Color(0.82f, 0.87f, 0.93f) : new Color(0.7f, 0.7f, 0.72f);
        q.size = new Vector3(6f, 30f, 6f);
        q.positiveFade = new Vector3(0.5f, 0.4f, 0.5f);
        q.negativeFade = new Vector3(0.5f, 0.1f, 0.5f);
        q.meanFreePath = 1f / Mathf.Lerp(1f / 400f, 1f / 18f, life);
        _sleeve.parameters = q;
        _sleeve.transform.position = Base + Vector3.up * 15f;
        if (!_sleeve.gameObject.activeSelf) _sleeve.gameObject.SetActive(true);
    }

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
        DropVisual();
        if (_ropeGo != null) Object.Destroy(_ropeGo);
        if (_rope != null) Object.Destroy(_rope);
        if (_ropeMist != null) Object.Destroy(_ropeMist);
        _ropeGo = null; _rope = null; _ropeMist = null;
        if (_wallGo != null) Object.Destroy(_wallGo);
        _wallGo = null;
        Wall.Clear();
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
