using System;
using System.Collections.Generic;
using DiceKingdoms.Interface;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace Weather;

// A strong storm may drop a tornado onto the land or a waterspout onto the sea, right under itself. It forms as real
// ones do: a funnel of cloud lowers out of a slowly wheeling collar, its tip thin and see-through, while a whirl of dust
// (or spray) rises off the ground under it; when they meet it is one funnel, thin at the foot and opening into the
// collar like a trumpet, bowing and turning, banded with the spiral of its spin, see-through at both ends. From high
// up, where the game draws the storm's cloud, the funnel reaches all the way up into it. Small lightning flickers in
// it, the debris it lifts is of the ground it crosses, and it leaves a track of pale flecks behind it. It wanders with
// its storm for half a minute to a minute, through woods but round buildings, and at its end lifts off the ground and
// draws back up into the cloud. Nothing is harmed.
internal static class Twister
{
    public static bool Active { get; private set; }
    public static Vector3 Base { get; private set; }
    public static float Top { get; private set; } = 9f;          // how high debris climbs before it is flung out
    public static float Width { get; private set; } = 1f;
    public static float Life01 { get; private set; }
    static bool _sea, _snow;
    static float _start, _life = 35f, _carry, _skirt, _track, _nextZap, _phase, _height = 13f;
    static float _tip = 1f, _whirl, _joined;       // how far down the funnel has come, the dust whirl under it, joined
    static Vector3 _offset, _lastTrack, _dodge;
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
    static readonly float[] Alphas = new float[Rings];
    static Tube _tube;
    static float _bottomY, _topY;
    static Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppStructArray<UnityEngine.Vector3> _gv, _gn;

    // The collar of cloud it hangs from.
    static GameObject _collarGo;
    static bool _collarPaper;
    static readonly List<(Transform T, float Angle, float Radius, float Height, float Size)> Collar = new();

    static float Rnd => (float)R.NextDouble();

    static Vector3? _pin;
    public static void PinTo(Vector3 at) { if (Active) _pin = new Vector3(at.x, 0f, at.z); }

    // Test: pin it right onto the building nearest this point.
    public static void PinToHouse(Vector3 near)
    {
        if (!Active || Houses.Count == 0) return;
        var best = Houses[0];
        foreach (var h in Houses) if ((h.At - near).sqrMagnitude < (best.At - near).sqrMagnitude) best = h;
        _pin = new Vector3(best.At.x, 0f, best.At.z);
        _dodge = Vector3.zero;
        Plugin.L.LogInfo($"Twister pinned onto a building at {best.At.x:0.0},{best.At.z:0.0} (reach {best.R:0.00}, keeps {Clearance:0.00} off).");
    }

    static string Nearest()
    {
        float gap = float.MaxValue;
        foreach (var (at, r) in Houses) gap = Mathf.Min(gap, (new Vector3(Base.x - at.x, 0f, Base.z - at.z)).magnitude - r);
        return Houses.Count > 0 ? $"{gap:0.00} from the nearest building's edge" : "no buildings";
    }
    public static void Test(Vector3 at, bool sea, bool still = false)
    {
        // Over the sea: the nearest open water.
        if (sea)
            for (int ring = 0, done = 0; ring <= 30 && done == 0; ring += 2)
                for (int i = 0; i < 16; i++)
                {
                    float a = i / 16f * Mathf.PI * 2f;
                    var q = at + new Vector3(Mathf.Cos(a), 0f, Mathf.Sin(a)) * ring;
                    Ground.Height(q, out float gy, out _);
                    if (gy <= Ground.WaterLevel + 0.01f) { at = q + new Vector3(Mathf.Cos(a), 0f, Mathf.Sin(a)) * 3f; done = 1; break; }
                }
        _pin = still ? at : null;
        // A grown storm right here, which drops its twister a second later.
        Thunder.Test(at, true, 150f, 3, 45f, true);
    }

    public static void Begin(Cell cell, Vector3 at, float life)
    {
        Clear();
        _cell = cell;
        _nextHouses = 0f;
        FindHouses(Time.time);
        at = Free(at);
        if (_pin.HasValue) _pin = new Vector3(at.x, 0f, at.z);
        _dodge = Vector3.zero;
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
        _tip = 1f; _whirl = 0f; _joined = 0f;
        Info = Tube.Available ? "one funnel, see-through" : "one funnel";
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
        // It keeps off buildings: going through one looks wrong. Woods it may cross.
        FindHouses(t);
        var p = (_pin ?? cellNow + _offset) + _dodge;
        _dodge += Dodge(p, dt);
        p = (_pin ?? cellNow + _offset) + _dodge;
        Ground.Height(p, out float gy, out var grid);
        bool sea = gy <= Ground.WaterLevel + 0.01f;
        _snow = grid != null && Ground.IsSnow(grid);
        Base = new Vector3(p.x, Mathf.Lerp(Base.y, gy, dt * 3f), p.z);
        // The funnel lowers from its collar while dust whirls up under it; they meet; at the end it lifts off the ground
        // and draws back up into the cloud, the dust settling.
        float life = Mathf.Clamp01(age / 5f) * Mathf.Clamp01((_life - age + 4f) / 6f);
        float lower = Mathf.SmoothStep(0f, 1f, Mathf.Clamp01(age / 9f)), lift = Mathf.SmoothStep(0f, 1f, Mathf.Clamp01((_life - age + 4f) / 6f));
        _tip = Mathf.Max(Mathf.Lerp(1.02f, -0.3f, lower), Mathf.Lerp(1.02f, -0.3f, lift));
        _whirl = Mathf.SmoothStep(0f, 1f, Mathf.Clamp01((age - 1f) / 4f)) * Mathf.Clamp01((_life - age + 2f) / 4f);
        float whirlTop = (0.7f + 1.6f * _whirl) / Mathf.Max(4f, _height);
        _joined = Mathf.Clamp01((whirlTop + 0.05f - _tip) / 0.2f);
        Life01 = Mathf.Max(0.35f * _whirl, _joined) * Mathf.Clamp01((_life - age + 1f) / 5f);
        Width = 0.5f + Life01 * 0.6f;
        Top = Mathf.Min(10f, _height * 0.8f);
        Plugin.Try("twister funnel", () => Funnel(t, dt, life, cellNow, sea));
        Plugin.Try("twister collar", () => CollarCloud(t, life));
        bool touching = Life01 > 0.15f;
        if (touching && _joined > 0.3f) Track(sea);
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

    // What it leaves behind on its way: a trail of pale flecks, on the land as on the sea.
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
            Ground.Height(at, out float gy, out _);
            if (gy <= Ground.WaterLevel + 0.01f) Bits.Foam(new Vector3(at.x, Ground.WaterLevel + 0.02f, at.z), 0.08f + Rnd * 0.1f, 14f + Rnd * 8f);
            else Bits.Foam(new Vector3(at.x, gy + 0.012f, at.z), 0.07f + Rnd * 0.09f, 18f + Rnd * 10f);
        }
    }

    static byte Debris(bool sea)
    {
        if (sea) return Cells.White;
        if (_snow) return R.Next(3) == 0 ? Cells.SnowShade : Cells.Snow;
        return R.Next(5) == 0 ? Cells.SummerDark : R.Next(2) == 0 ? Cells.BrownLight : Cells.BrownDark;
    }

    // Pale like the game's own tornado; a touch of the dust it raises on the land.
    static Color Tint(bool sea) => sea ? new Color(0.84f, 0.9f, 0.96f, 1f) : _snow ? new Color(0.88f, 0.9f, 0.93f, 1f) : new Color(0.76f, 0.73f, 0.68f, 1f);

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
            // With the see-through tube to show it, this paper funnel only casts the shadow of its denser part.
            mr.shadowCastingMode = Tube.Available ? ShadowCastingMode.ShadowsOnly : ShadowCastingMode.On;
            if (Tube.Available) _tube = new Tube("dice-weather-twister-mist", Sides, Rings);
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
        // It always spans ground to collar; what shows of it is the part the tip has come down to, and the whirl of dust.
        float down = Mathf.SmoothStep(0f, 1f, life);
        var bottom = Base;
        var top = new Vector3(Mathf.Lerp(Base.x, cellNow.x, 0.3f), Base.y + H, Mathf.Lerp(Base.z, cellNow.z, 0.3f));
        var flat = top - Base; flat.y = 0f;
        if (flat.magnitude > H * 0.35f) top = Base + flat.normalized * (H * 0.35f) + Vector3.up * H;
        var axis = top - bottom;
        var s1 = Vector3.Cross(axis, Vector3.up).normalized;
        var s2 = Vector3.Cross(axis, s1).normalized;
        float bow = H * 0.07f * Mathf.Sin(t * 0.4f + _phase), bow2 = H * 0.035f * Mathf.Sin(t * 0.27f + _phase * 2f);
        float neck = (0.2f + 0.1f * Width) * Mathf.Lerp(0.3f, 1f, life);
        float crown = Mathf.Lerp(2.5f, 4.5f, cloudSeen) * Mathf.Lerp(0.45f, 1f, life);
        float skirt = 0.35f * Width * _joined;
        float spin = t * 2.6f;
        // Its tip fades out over a couple of units and narrows to a point while it is still coming down; the whirl is a
        // squat sleeve of dust wider than the foot; both ends of the joined funnel stay see-through.
        float soft = 2.5f / H, whirlTop = (0.7f + 1.6f * _whirl) / H, whirlR = (0.55f + 0.35f * Width) * Mathf.Lerp(0.6f, 1f, _whirl);
        float cover = sea ? 0.76f : 0.82f;
        for (int j = 0; j < Rings; j++)
        {
            float f = j / (float)(Rings - 1);
            Centres[j] = bottom + axis * f + s1 * (Mathf.Sin(f * Mathf.PI) * bow) + s2 * (Mathf.Sin(f * Mathf.PI * 2f + t * 0.7f) * bow2 * f);
            // A funnel opening steadily from a thin foot into the collar; the foot flares out into the dust it raises,
            // and slow bulges climb it.
            float r = Mathf.Lerp(neck, crown, Mathf.Pow(f, 1.45f)) + skirt * Mathf.Pow(Mathf.Clamp01(1f - f / 0.05f), 2f);
            r *= Mathf.Lerp(0.15f, 1f, Mathf.SmoothStep(0f, 1f, Mathf.Clamp01((f - _tip) / (soft * 1.6f))));
            float funnel = cover * Mathf.SmoothStep(0f, 1f, Mathf.Clamp01((f - _tip + soft * 0.3f) / soft));
            float w = _whirl * (1f - Mathf.SmoothStep(0f, 1f, Mathf.Clamp01((f - whirlTop * 0.35f) / (whirlTop * 0.65f))));
            // The whirl opens upward like a bush of dust, thin enough to see through.
            r = Mathf.Lerp(r, whirlR * (0.65f + 0.5f * Mathf.Clamp01(f / whirlTop)), w * (1f - 0.5f * _joined));
            float a = Mathf.Max(funnel, 0.38f * w);
            a *= Mathf.Lerp(0.4f, 1f, Mathf.Clamp01(f / 0.06f)) * (1f - 0.75f * Mathf.SmoothStep(0f, 1f, Mathf.Clamp01((f - 0.86f) / 0.14f)));
            Alphas[j] = a;
            Radii[j] = r * (1f + 0.07f * Mathf.Sin(f * 11f - t * 3.1f));
        }
        // The thread of its spin: a spiral ridge winding up it, like the game's own tornado, turning as it climbs.
        float bands = Mathf.Max(7f, H * 0.6f);
        _bottomY = bottom.y; _topY = top.y;
        if (_tube != null && _tube.Go != null)
        {
            for (int j = 0; j < Rings; j++) { _tube.Centre[j] = Centres[j]; _tube.Radius[j] = Radii[j]; _tube.Alpha[j] = Alphas[j]; }
            // Spray over dark water needs to be paler than dust over the land to show.
            _tube.Build(sea ? Tint(true) * 1.45f : Tint(false), spin, (f, u) => Thread(f * bands + u - t * 1.7f), s1, s2);
        }
        // The paper funnel: the shadow of what is dense enough to cast one (or, without the tube, the funnel itself).
        int k = 0;
        for (int j = 0; j < Rings - 1; j++)
            for (int s = 0; s < Sides; s++)
            {
                float u0 = s / (float)Sides, u1 = (s + 1) / (float)Sides;
                float f0 = j / (float)(Rings - 1), f1 = (j + 1) / (float)(Rings - 1);
                float a0 = u0 * Mathf.PI * 2f + spin, a1 = u1 * Mathf.PI * 2f + spin;
                float m0 = Alphas[j] > 0.45f ? 1f : 0f, m1 = Alphas[j + 1] > 0.45f ? 1f : 0f;
                float r00 = m0 * Radii[j] * Thread(f0 * bands + u0 - t * 1.7f), r01 = m0 * Radii[j] * Thread(f0 * bands + u1 - t * 1.7f);
                float r10 = m1 * Radii[j + 1] * Thread(f1 * bands + u0 - t * 1.7f), r11 = m1 * Radii[j + 1] * Thread(f1 * bands + u1 - t * 1.7f);
                var p0 = Centres[j] + (s1 * Mathf.Cos(a0) + s2 * Mathf.Sin(a0)) * r00;
                var p1 = Centres[j] + (s1 * Mathf.Cos(a1) + s2 * Mathf.Sin(a1)) * r01;
                var p2 = Centres[j + 1] + (s1 * Mathf.Cos(a1) + s2 * Mathf.Sin(a1)) * r11;
                var p3 = Centres[j + 1] + (s1 * Mathf.Cos(a0) + s2 * Mathf.Sin(a0)) * r10;
                var n = Vector3.Cross(p1 - p0, p3 - p0).normalized;
                if (Vector3.Dot(n, p0 - Centres[j]) < 0f) n = -n;
                if (n.sqrMagnitude < 0.5f) n = Vector3.up;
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
            // Of the storm's own cloud, so the collar is a piece of it (and lights up with its lightning).
            var cloud = _cell != null ? Thunder.CloudMaterial(_cell) : null;
            _collarPaper = cloud == null;
            var mat = cloud ?? Ground.Paper();
            for (int i = 0; i < 12; i++)
            {
                var go = new GameObject("puff");
                go.transform.SetParent(_collarGo.transform, false);
                go.layer = Ground.Layer();
                go.AddComponent<MeshFilter>().sharedMesh = Thunder.PuffMesh;
                var mr = go.AddComponent<MeshRenderer>();
                mr.sharedMaterial = mat;
                mr.shadowCastingMode = ShadowCastingMode.On;
                Collar.Add((go.transform, i / 12f * Mathf.PI * 2f + Rnd * 0.4f, 0.6f + Rnd * 0.5f, -0.25f + Rnd * 0.5f, 0.55f + Rnd * 0.45f));
            }
        }
        if (_collarPaper) foreach (var (tr, _, _, _, _) in Collar) tr.GetComponent<MeshRenderer>().SetPropertyBlock(_block);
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

    public static string Describe() => Active ? $"twister at {Base.x:0.0},{Base.z:0.0} height {_height:0.0}, tip {_tip:0.00} whirl {_whirl:0.00} joined {_joined:0.00}, neck {Radii[0]:0.00} crown {Radii[Rings - 1]:0.00}, life {Life01:0.00}, dodge {_dodge.x:0.0},{_dodge.z:0.0}, {Nearest()}, tube {(_tube != null && _tube.Go != null ? "on" : "off")}" : "no twister";

    // ---- keeping off buildings ----

    static readonly List<(Vector3 At, float R)> Houses = new();
    static readonly Dictionary<int, float> HouseRadius = new();
    static float _nextHouses;

    static void FindHouses(float t)
    {
        if (t < _nextHouses) return;
        _nextHouses = t + 1f;
        Houses.Clear();
        foreach (var bv in Object.FindObjectsOfType<DiceKingdoms.Game.BuildingVisual>())
        {
            if (bv == null || !bv.isActiveAndEnabled) continue;
            var at = (Vector3)bv.transform.position;
            int id = bv.GetInstanceID();
            if (!HouseRadius.TryGetValue(id, out float r))
            {
                // How far it reaches from its middle, from its meshes (not its fire and smoke).
                r = 0.5f;
                bool any = false;
                Bounds b = default;
                foreach (var mr in bv.GetComponentsInChildren<MeshRenderer>())
                {
                    if (mr == null) continue;
                    if (!any) { b = mr.bounds; any = true; } else b.Encapsulate(mr.bounds);
                }
                if (any) r = Mathf.Clamp(Mathf.Max(Mathf.Max(b.max.x - at.x, at.x - b.min.x), Mathf.Max(b.max.z - at.z, at.z - b.min.z)), 0.4f, 3f);
                HouseRadius[id] = r;
            }
            Houses.Add((at, r));
        }
    }

    // How far its foot, dust and all, keeps from a building's edge.
    static float Clearance => 0.9f + 0.4f * Width;

    // Out of any building's clearance at once; in a band just outside it, a gentle shove so it curves round.
    static Vector3 Dodge(Vector3 p, float dt)
    {
        var push = Vector3.zero;
        float foot = Clearance;
        foreach (var (at, r) in Houses)
        {
            float dx = p.x - at.x, dz = p.z - at.z, d = Mathf.Sqrt(dx * dx + dz * dz), c = r + foot;
            if (d >= c + 1.5f) continue;
            var dir = d > 0.001f ? new Vector3(dx / d, 0f, dz / d) : new Vector3(1f, 0f, 0f);
            float over = c - d;
            push += dir * (over > 0f ? over * Mathf.Min(1f, dt * 6f) : (1.5f + over) / 1.5f * 0.8f * dt);
        }
        return push;
    }

    // A spot near this one clear of buildings, to come down on.
    static Vector3 Free(Vector3 at)
    {
        bool Clear(Vector3 q)
        {
            foreach (var (h, r) in Houses)
                if ((new Vector3(q.x - h.x, 0f, q.z - h.z)).magnitude < r + Clearance + 0.5f) return false;
            return true;
        }
        if (Clear(at)) return at;
        for (int ring = 1; ring <= 10; ring++)
            for (int i = 0; i < 12; i++)
            {
                float a = (i + ring * 0.37f) / 12f * Mathf.PI * 2f;
                var q = at + new Vector3(Mathf.Cos(a), 0f, Mathf.Sin(a)) * ring;
                if (Clear(q)) return q;
            }
        return at;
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
        if (_funnelGo != null) Object.Destroy(_funnelGo);
        if (_funnel != null) Object.Destroy(_funnel);
        _tube?.Destroy();
        _tube = null;
        _dodge = Vector3.zero;
        _funnelGo = null; _funnel = null;
        if (_collarGo != null) Object.Destroy(_collarGo);
        _collarGo = null;
        Collar.Clear();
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
