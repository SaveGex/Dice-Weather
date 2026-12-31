using System.Collections.Generic;
using DiceKingdoms.Environment;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Weather;

// The rain leaves puddles. A map of wetness over the whole board fills where the rain actually falls and dries slowly
// once it has passed (a minute and a half or so). Puddles lie in the low spots of the flat ground (a fixed pattern of
// noise decides which spots are low): they open as the ground there gets wet, the lowest first, grow while it rains and
// shrink away as it dries, so they come and go in their own shapes, never by the tiles. A puddle is dark and smooth as a
// mirror: the sky, the lightning and the lit windows glint in it. (The game has no see-through version of the
// lighting shader, so the ground itself cannot be darkened: a puddle is solid, as water lying on the ground looks.)
internal static class Wet
{
    const int N = 256;                    // wetness map size
    static float[] _wet, _low;            // wetness 0..1, and how low (wet-prone) each spot is
    static Vector3 _origin;               // the map's corner (x, z) in the world
    static float _size, _next, _total;
    public static float FillSeconds = 14f, DrySeconds = 90f, Gloss = 0.8f;
    public static Color Tint = new(0.2f, 0.24f, 0.27f, 1f);
    public static bool Sea = true;
    public static readonly Dictionary<string, float> SeaFloats = new()
    {
        ["_ShorelineFoamThreshold"] = 50f, ["_ShorelineFoamAmplitude"] = 0f, ["_FoamThreshold"] = 50f, ["_SeaFoamThreshold"] = 50f,
        ["_WaveFoamNoiseThreshold"] = 50f, ["_WaveDiffuseNoiseThreshold"] = 50f, ["_ShorelineThreshold"] = 0f, ["_ShorelineAmplitude"] = 0f,
    };
    // Grey-blue still water, the shoreline band and every foam out of it.
    static readonly Color PuddleWater = new(0.28f, 0.36f, 0.43f);
    public static readonly Dictionary<string, Color> SeaColours = new()
    {
        ["_ColorDeep"] = PuddleWater, ["_ColorTint"] = PuddleWater, ["_DeepColor"] = PuddleWater, ["_ShallowColor"] = PuddleWater,
        ["_ShorelineColor"] = PuddleWater, ["_ColorEcumeLoin"] = PuddleWater, ["_FoamColor"] = PuddleWater,
    };
    public static void Set(string k, float v) { SeaFloats[k] = v; if (_mat != null) _mat.SetFloat(k, v); }
    public static void Set(string k, Color c) { SeaColours[k] = c; if (_mat != null) _mat.SetColor(k, c); }

    struct Site { public Vector3 Pos; public float Max, Low, Angle; public int Shape; }
    static readonly List<Site> Sites = new();
    static int _sitesRound = -1;
    const int Shapes = 4;
    static readonly float[][] Outline = new float[Shapes][];   // radius at each of the outline's points
    const int Points = 28, MaxShown = 1500;
    static Material _mat;
    static Mesh _mesh;
    static GameObject _go;
    static Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppStructArray<UnityEngine.Vector3> _v, _n;
    static Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppStructArray<Vector4> _t;
    static Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppStructArray<int> _tri;
    public static int Shown;

    public static float Amount => _total;

    public static void Frame(float dt, float t)
    {
        bool on = Plugin.Rain.Value && Plugin.WetGround.Value && !Sky.Winter;
        if (!on) { if (_wet != null) Clear(); return; }
        if (t >= _next)
        {
            float step = t - (_next - 0.2f);
            _next = t + 0.2f;
            if (step <= 0f || step > 1f) step = 0.2f;
            Plugin.Try("wet ground", () => Update(step, t));
            Plugin.Try("puddles", Draw);
        }
    }

    static void Update(float dt, float t)
    {
        if (_wet == null) Make();
        if (_sitesRound != Sky.Round) Place();
        float fill = dt / FillSeconds, dry = dt / DrySeconds;
        float total = 0f;
        for (int i = 0; i < _wet.Length; i++)
        {
            float w = _wet[i];
            if (w > 0f) { w -= dry * (1.3f - 0.6f * _low[i]); if (w < 0f) w = 0f; _wet[i] = w; total += w; }
        }
        float cell = _size / N;
        foreach (var c in Thunder.Cells)
        {
            if (t < c.Born) continue;
            if (c.Raining(t) <= 0.02f) continue;
            var centre = c.Centre(t);
            float r = c.Radius * 1.15f;
            int x0 = Mathf.Max(0, (int)((centre.x - r - _origin.x) / cell)), x1 = Mathf.Min(N - 1, (int)((centre.x + r - _origin.x) / cell));
            int z0 = Mathf.Max(0, (int)((centre.z - r - _origin.z) / cell)), z1 = Mathf.Min(N - 1, (int)((centre.z + r - _origin.z) / cell));
            for (int z = z0; z <= z1; z++)
                for (int x = x0; x <= x1; x++)
                {
                    var p = new Vector3(_origin.x + (x + 0.5f) * cell, 0f, _origin.z + (z + 0.5f) * cell);
                    float rain = Thunder.RainAt(p, t);
                    if (rain <= 0.01f) continue;
                    int i = z * N + x;
                    _wet[i] = Mathf.Min(1f, _wet[i] + fill * rain * (0.7f + 0.6f * _low[i]));
                }
        }
        _total = total / (N * N);
    }

    static void Make()
    {
        var c = Sky.MapCentre;
        _size = Sky.MapRadius * 2f;
        _origin = new Vector3(c.x - Sky.MapRadius, 0f, c.z - Sky.MapRadius);
        _wet = new float[N * N];
        _low = new float[N * N];
        float cell = _size / N;
        for (int z = 0; z < N; z++)
            for (int x = 0; x < N; x++)
                _low[z * N + x] = Low(_origin.x + x * cell, _origin.z + z * cell);
        _sitesRound = -1;
    }

    static float Low(float x, float z)
    {
        float n = Noise.Perlin(x * 0.18f + 31.7f, z * 0.18f + 7.3f) * 0.65f + Noise.Perlin(x * 0.55f + 3.1f, z * 0.55f + 91.4f) * 0.35f;
        return Mathf.Clamp01((n - 0.25f) * 2f);
    }

    static float WetAt(Vector3 p)
    {
        float cell = _size / N;
        int x = (int)((p.x - _origin.x) / cell), z = (int)((p.z - _origin.z) / cell);
        if ((uint)x >= N || (uint)z >= N) return 0f;
        return _wet[z * N + x];
    }

    // Where puddles can lie: flat open ground in the low spots, a few per tile, each with its own size and shape.
    static void Place()
    {
        _sitesRound = Sky.Round;
        Sites.Clear();
        var rnd = new System.Random(1234 + Sky.Round);
        const float step = 1.15f;
        foreach (var g in Ground.All)
        {
            Vector3 o = g.transform.position;
            var size = g.size;
            for (float z = 0.3f; z < size.y - 0.3f; z += step)
                for (float x = 0.3f; x < size.x - 0.3f; x += step)
                {
                    var p = new Vector3(o.x + x + (float)rnd.NextDouble() * step * 0.8f, 0f, o.z + z + (float)rnd.NextDouble() * step * 0.8f);
                    float low = Low(p.x, p.z);
                    if (low < 0.5f) continue;
                    if (!Ground.Solid(p, out float y)) continue;
                    float max = Mathf.Lerp(0.1f, 0.36f, (low - 0.5f) / 0.5f) * (0.7f + 0.6f * (float)rnd.NextDouble());
                    // Room for it: the ground stays flat as far as it reaches.
                    bool flat = true;
                    for (int k = 0; k < 6 && flat; k++)
                    {
                        float a = k * Mathf.PI / 3f;
                        if (!Ground.Height(p + new Vector3(Mathf.Cos(a) * max, 0f, Mathf.Sin(a) * max), out float h, out _) || Mathf.Abs(h - y) > 0.02f) flat = false;
                    }
                    if (!flat) continue;
                    Sites.Add(new Site { Pos = new Vector3(p.x, y + 0.006f, p.z), Max = max, Low = low, Angle = (float)rnd.NextDouble() * 360f, Shape = rnd.Next(Shapes) });
                }
        }
        Plugin.L.LogInfo($"Wet ground: {Sites.Count} places for puddles.");
    }

    // Five times a second: the puddles near the view, as wide as the ground under them is wet, in one mesh.
    static void Draw()
    {
        if (_wet == null || Sites.Count == 0 || _total <= 0f) { Shown = 0; if (_go != null && _go.activeSelf) _go.SetActive(false); return; }
        if (_mat == null) MakeLook();
        var f = View.Focus;
        float reach = View.Wide * 0.75f + 8f, reach2 = reach * reach;
        int shown = 0;
        foreach (var s in Sites)
        {
            if (shown >= MaxShown) break;
            float dx = s.Pos.x - f.x, dz = s.Pos.z - f.z;
            if (dx * dx + dz * dz > reach2) continue;
            float w = WetAt(s.Pos);
            if (w <= 0f) continue;
            float open = Mathf.Clamp01((w - (0.62f - 0.42f * s.Low)) * 2.6f);
            if (open <= 0.04f) continue;
            float r = s.Max * Mathf.Sqrt(open);
            var outline = Outline[s.Shape];
            float ang = s.Angle * Mathf.Deg2Rad;
            int b = shown * (Points + 1);
            _v[b] = s.Pos;
            for (int i = 0; i < Points; i++)
            {
                float a = ang + i * Mathf.PI * 2f / Points, rr = r * outline[i];
                _v[b + 1 + i] = new UnityEngine.Vector3(s.Pos.x + Mathf.Cos(a) * rr, s.Pos.y, s.Pos.z + Mathf.Sin(a) * rr);
            }
            shown++;
        }
        // The puddles not shown fold to nothing.
        for (int i = shown * (Points + 1); i < Shown * (Points + 1); i++) _v[i] = UnityEngine.Vector3.zero;
        Shown = shown;
        if (shown == 0) { if (_go.activeSelf) _go.SetActive(false); return; }
        _mesh.vertices = _v;
        _mesh.RecalculateBounds();
        if (!_go.activeSelf) _go.SetActive(true);
    }

    // A puddle reflects the sky, which the game does not give its reflections: so it takes the sky's grey-blue itself,
    // and is smooth enough for the sun, the lightning and the lit windows to glint in.
    public static void Restyle()
    {
        if (_mat == null || _mat.shader.name != "HDRP/Lit") return;
        _mat.SetColor("_BaseColor", Tint);
        _mat.SetFloat("_Smoothness", Gloss);
    }

    static void MakeLook()
    {
        var sea = Thunder.WaterMat;
        if (Sea && sea != null)
        {
            // The game's own water, still: no waves, no foam out in the open.
            _mat = new Material(sea) { name = "dice-weather-puddle" };
            _mat.SetFloat("_DisplacementAmplitude", 0f);
            foreach (var (k, v) in SeaFloats) _mat.SetFloat(k, v);
            foreach (var (k, v) in SeaColours) _mat.SetColor(k, v);
        }
        else
        {
            _mat = new Material(Shader.Find("HDRP/Lit")) { name = "dice-weather-puddle" };
            _mat.SetFloat("_Metallic", 0f);
        }
        _mat.hideFlags = HideFlags.HideAndDontSave;
        Restyle();
        // A puddle's outline: a round pushed in and out by smooth noise.
        for (int k = 0; k < Shapes; k++)
        {
            Outline[k] = new float[Points];
            for (int i = 0; i < Points; i++)
            {
                float a = i * Mathf.PI * 2f / Points;
                Outline[k][i] = 0.62f + 0.38f * Noise.Perlin(Mathf.Cos(a) * 1.3f + k * 7.1f, Mathf.Sin(a) * 1.3f + k * 3.7f);
            }
        }
        int nv = MaxShown * (Points + 1);
        _v = new Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppStructArray<UnityEngine.Vector3>(nv);
        _n = new Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppStructArray<UnityEngine.Vector3>(nv);
        _t = new Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppStructArray<Vector4>(nv);
        _tri = new Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppStructArray<int>(MaxShown * Points * 3);
        for (int i = 0; i < nv; i++) { _n[i] = UnityEngine.Vector3.up; _t[i] = new Vector4(1f, 0f, 0f, 1f); }
        for (int p = 0; p < MaxShown; p++)
        {
            int b = p * (Points + 1), t = p * Points * 3;
            for (int i = 0; i < Points; i++) { _tri[t + i * 3] = b; _tri[t + i * 3 + 1] = b + 1 + (i + 1) % Points; _tri[t + i * 3 + 2] = b + 1 + i; }
        }
        _mesh = new Mesh { name = "dice-weather-puddles", indexFormat = UnityEngine.Rendering.IndexFormat.UInt32 };
        _mesh.hideFlags = HideFlags.HideAndDontSave;
        _mesh.MarkDynamic();
        _mesh.vertices = _v; _mesh.normals = _n; _mesh.tangents = _t; _mesh.triangles = _tri;
        _go = new GameObject("dice-weather-puddles");
        Object.DontDestroyOnLoad(_go);
        _go.AddComponent<MeshFilter>().sharedMesh = _mesh;
        var r = _go.AddComponent<MeshRenderer>();
        r.sharedMaterial = _mat;
        r.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
        _go.SetActive(false);
        Shown = 0;
    }

    public static void Clear()
    {
        if (_go != null) Object.Destroy(_go);
        if (_mesh != null) Object.Destroy(_mesh);
        if (_mat != null) Object.Destroy(_mat);
        _go = null; _mesh = null; _mat = null;
        _wet = null; _low = null;
        Sites.Clear();
        _sitesRound = -1;
        _total = 0f;
        Shown = 0;
    }

    // Test: soak the ground under the view (amount 0..1).
    public static void Soak(float amount)
    {
        if (_wet == null) Make();
        float cell = _size / N;
        var f = View.Focus;
        float r = 12f;
        for (int z = 0; z < N; z++)
            for (int x = 0; x < N; x++)
            {
                float dx = _origin.x + (x + 0.5f) * cell - f.x, dz = _origin.z + (z + 0.5f) * cell - f.z;
                float d = Mathf.Sqrt(dx * dx + dz * dz);
                if (d < r) _wet[z * N + x] = Mathf.Max(_wet[z * N + x], amount * Mathf.Clamp01((r - d) / 4f));
            }
        _total = Mathf.Max(_total, 0.01f);
    }
}

// Under a storm the game's own trees, grass and crops bend further in the wind (the swaying of its shader, which has no
// speed to change, only how far up and how hard the bend reaches; both change smoothly).
internal static class Sway
{
    static readonly List<(Material M, float Height, float Power)> Mats = new();
    static readonly HashSet<int> Seen = new();
    static float _k, _applied = -1f, _nextScan;
    static readonly int WindHeight = Shader.PropertyToID("_WindHeight"), WindPower = Shader.PropertyToID("_WindCurvaturePower");
    public static float HeightCut = 0.45f, PowerCut = 0f;

    public static void Frame(float dt, float t)
    {
        float want = Plugin.Gusts.Value ? Mathf.Clamp01(Sky.StormLevel * 1.1f + Sky.RainLevel * 0.25f) : 0f;
        _k = Mathf.MoveTowards(_k, want, dt * 0.15f);
        if (_k <= 0.001f && _applied <= 0f) return;
        if (t > _nextScan) { _nextScan = t + 10f; Plugin.Try("sway scan", Scan); }
        if (Mathf.Abs(_k - _applied) < 0.01f) return;
        _applied = _k;
        foreach (var (m, h, p) in Mats)
        {
            if (m == null) continue;
            m.SetFloat(WindHeight, h * (1f - HeightCut * _k));
            m.SetFloat(WindPower, Mathf.Max(0.5f, p * (1f - PowerCut * _k)));
        }
        if (_k <= 0.001f) Restore();
    }

    static void Scan()
    {
        foreach (var g in Ground.All)
            foreach (var root in new[] { g.natureParent, g.transform.Find("Buildings") })
            {
                if (root == null) continue;
                foreach (var r in root.GetComponentsInChildren<Renderer>(false))
                {
                    var m = r != null ? r.sharedMaterial : null;
                    if (m == null || !m.HasProperty(WindHeight) || !Seen.Add(m.GetInstanceID())) continue;
                    Mats.Add((m, m.GetFloat(WindHeight), m.HasProperty(WindPower) ? m.GetFloat(WindPower) : 2f));
                }
            }
        _applied = -1f;
    }

    public static void Restore()
    {
        foreach (var (m, h, p) in Mats) if (m != null) { m.SetFloat(WindHeight, h); m.SetFloat(WindPower, p); }
        _applied = -1f;
        _k = 0f;
    }
}
