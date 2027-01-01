using System;
using System.IO;
using System.Text;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;
using UV2 = UnityEngine.Vector2;
using UV3 = UnityEngine.Vector3;

namespace Weather;

// Low-poly swell on the open sea. The game draws its sea flat in one colour (its shader does not shade by the surface's
// slope, so moving the sheet itself shows nothing), so the waves are laid over it as light: a see-through sheet of flat
// triangles just above the water, each coloured by how a facet of a few long running waves (Gerstner waves, peaked crests
// and broad troughs) would catch the light:
// - faces turned to the sun a little lighter, faces turned away a little darker, like the islands' own facets;
// - the sky mirrored in faces turned away from the eye (water mirrors more of the sky the flatter it is seen);
// - the sun glinting off the faces that mirror it to the eye, a glittering path when it is low;
// - white caps on the steepest crests when a storm is near.
// The waves run with the wind, grow under storms, die down near the islands, and the triangles grow with the zoom so
// they keep their size on screen. The game's sea, its colours, foam and shores stay as they are underneath.
internal static class Waves
{
    // Tuning (test: "waves KEY VALUE").
    public static float Calm = 0.1f, Breeze = 0.14f, Rough = 0.55f, Len = 1f, Speed = 1f, Choppy = 0.8f, G = 1.4f;
    public static float Lit = 0.5f, Mirror = 0.5f, Glint = 2.2f, GlintW = 0.06f, Sparkle = 0.2f, GlintMax = 0.08f, Cap = 0.45f, FoamJ = 0.6f, FoamMin = 0.3f, CapAt = 0.25f, Density = 0.35f, Vary = 0.35f, Boost = 0.3f;
    public static float ShoreIn = 1.5f, ShoreOut = 9f, Force = 0f, Step = 1f, Rate = 60f;
    public static int N = 64;
    public static bool Test = true, AutoStep = true;

    // The waves: uneven directions round the wind and uneven lengths, each match a little different again (turned,
    // stretched, shifted at random), so no rows line up.
    const int Comps = 8;
    static readonly float[] CAng = { 0f, 0.31f, -0.47f, 0.73f, -0.88f, 1.21f, -1.37f, 0.12f };
    static readonly float[] CLen = { 11.3f, 8.9f, 7.1f, 6.2f, 5.3f, 4.6f, 3.9f, 13.7f };
    static readonly float[] CW = { 1f, 0.75f, 0.62f, 0.5f, 0.42f, 0.34f, 0.28f, 0.55f };
    static readonly float[] WAng = new float[Comps], WLen = new float[Comps], CPh = new float[Comps];
    static readonly float[] Dx = new float[Comps], Dz = new float[Comps], K = new float[Comps], Om = new float[Comps];
    static readonly float[] U = new float[Comps], Q = new float[Comps];
    static float _baseAng = float.NaN;

    static Material _sea;
    static GameObject _go;
    static Mesh _mesh;
    static int _n, _cx = int.MinValue, _cz = int.MinValue;
    static float _step, _y = float.NaN, _lastT = -1f, _oy;
    static float _ox0, _oz0;
    static bool _shown, _hasLand;
    // A match's first moments (islands, sun and wind still settling) show no swell; then it comes up gently.
    static float _showT = -1f, _fade;
    public static float Delay = 2.5f, FadeIn = 5f;

    // The grid's corners (N+1 squared): displaced position, how far the water bunches up (white caps), how high the
    // sea runs there.
    static float[] _px, _py, _pz, _jac, _amp, _crest;
    static Color[] _c;
    static Il2CppStructArray<Color> _gc;

    // Distance to land (world units), on a 1-unit grid over the map.
    static float[] _shore;
    static int _sw, _sh;
    static float _sx, _sz, _nextField;

    // Light for this frame.
    static Vector3 _eye, _toSun;
    static Color _sunC, _skyC;
    static float _lightK, _glintK, _night, _seaLum, _skyLum, _lumMax, _darkMax, _gain, _t;

    public static float Ms;
    static float _maxAmp;
    static long _ticks;
    static int _frames, _caps, _capCount;

    static bool Wanted => Test && Plugin.SeaWaves.Value;

    public static void Frame(float dt, float t)
    {
        if (!Wanted) { if (_shown) Off(); return; }
        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        try { Draw(t); }
        finally
        {
            _ticks += System.Diagnostics.Stopwatch.GetTimestamp() - t0;
            if (++_frames >= 240) { Ms = (float)(_ticks * 1000.0 / System.Diagnostics.Stopwatch.Frequency / _frames); _ticks = 0; _frames = 0; }
        }
    }

    static bool FindSea()
    {
        if (_sea != null) return true;
        foreach (var r in Object.FindObjectsOfType<MeshRenderer>())
        {
            var m = r.sharedMaterial;
            if (r.name == "water" && m != null && m.shader != null && m.shader.name.Contains("Water")) { _sea = m; _y = r.transform.position.y; break; }
        }
        return _sea != null;
    }

    static bool Make()
    {
        if (_go != null) return true;
        var mat = Tube.Mat();
        if (mat == null) return false;
        _go = new GameObject("dice-weather-sea-swell");
        Object.DontDestroyOnLoad(_go);
        _go.layer = Ground.Layer();
        _mesh = new Mesh { name = "dice-weather-sea-swell", indexFormat = IndexFormat.UInt32 };
        _mesh.hideFlags = HideFlags.HideAndDontSave;
        _mesh.MarkDynamic();
        _go.AddComponent<MeshFilter>().sharedMesh = _mesh;
        var r = _go.AddComponent<MeshRenderer>();
        // Over the sea, under the rain and everything else see-through.
        var m = new Material(mat) { name = "dice-weather-sea-swell", renderQueue = 2980 };
        m.hideFlags = HideFlags.HideAndDontSave;
        r.sharedMaterial = m;
        r.shadowCastingMode = ShadowCastingMode.Off;
        r.receiveShadows = false;
        return true;
    }

    static void Draw(float t)
    {
        if (!FindSea() || !Make()) return;
        if (_shore == null || Time.unscaledTime > _nextField) { bool got = Field(); _hasLand |= got; _nextField = Time.unscaledTime + (got ? 30f : 1f); }
        if (!_hasLand) { if (_shown) Off(); return; }
        if (!_shown) { _shown = true; _go.SetActive(true); _lastT = -1f; _showT = Time.unscaledTime; }
        float fade = Mathf.Clamp01((Time.unscaledTime - _showT - Delay) / FadeIn);
        fade = fade * fade * (3f - 2f * fade);
        if (fade != _fade) { _fade = fade; _lastT = -1f; }
        if (AutoStep)
        {
            // Finer facets close up, coarser far out, so they stay about the same size on screen. The size follows the
            // zoom smoothly (no jump from one size to the next), and keeps still while the view does.
            float want = Math.Clamp(View.Height / 20f, 1f, 8f);
            if (MathF.Abs(want / Step - 1f) > 0.01f) Step = want;
        }
        bool rebuilt = false;
        if (_n != N || _px == null) { Alloc(); rebuilt = true; }
        // Over the game's sea even where its own wobble lifts it.
        float y = _y + _sea.GetFloat("_DisplacementAmplitude") + 0.08f;
        var f = View.Focus;
        float snap = Step * 2f;
        int cx = (int)MathF.Round(f.x / snap), cz = (int)MathF.Round(f.z / snap);
        if (rebuilt || cx != _cx || cz != _cz || _step != Step || MathF.Abs(_oy - y) > 0.01f)
        {
            _cx = cx; _cz = cz; _oy = y; _step = Step;
            Place(y);
            _lastT = -1f;
        }
        // No more often than the screen needs (the sea is slow).
        if (_lastT >= 0f && t - _lastT < 1f / Rate) return;
        _lastT = t;
        Colour(t);
    }

    static void Alloc()
    {
        _n = N;
        int c = (_n + 1) * (_n + 1), v = _n * _n * 6;
        _px = new float[c]; _py = new float[c]; _pz = new float[c]; _jac = new float[c]; _amp = new float[c]; _crest = new float[c];
        _c = new Color[v];
        _gc = new Il2CppStructArray<Color>(v);
        _mesh.Clear();
        var tris = new int[v];
        for (int i = 0; i < v; i++) tris[i] = i;
        var uv = new Il2CppStructArray<UV2>(v);
        for (int i = 0; i < v; i++) uv[i] = new UV2(0.5f, 0.5f);
        // The sheet's flat triangles, the diagonal turning from cell to cell so no direction shows. They lie in the
        // sheet's own space: moving with the view only moves the sheet (by two cells, so the pattern keeps its place).
        var vs = new Vector3[v];
        int o = 0;
        for (int j = 0; j < _n; j++)
            for (int i = 0; i < _n; i++)
            {
                var a = new Vector3(i, 0f, j);
                var b = new Vector3(i + 1, 0f, j);
                var cc = new Vector3(i + 1, 0f, j + 1);
                var d = new Vector3(i, 0f, j + 1);
                if (((i + j) & 1) == 0) { vs[o++] = a; vs[o++] = cc; vs[o++] = b; vs[o++] = a; vs[o++] = d; vs[o++] = cc; }
                else { vs[o++] = a; vs[o++] = d; vs[o++] = b; vs[o++] = b; vs[o++] = d; vs[o++] = cc; }
            }
        var gv = new Il2CppStructArray<UV3>(v);
        Bits.Copy(vs, gv);
        _mesh.vertices = gv;
        _mesh.colors = _gc;
        _mesh.uv = uv;
        _mesh.triangles = new Il2CppStructArray<int>(tris);
        // In cells: the sheet is scaled to the facet size.
        float half = _n * 0.5f;
        _mesh.bounds = new Bounds(new Vector3(half, 0f, half), new Vector3(half * 2f + 2f, 2f, half * 2f + 2f));
        _cx = int.MinValue;
    }

    static void Place(float y)
    {
        float half = _n * _step * 0.5f;
        _ox0 = _cx * _step * 2f - half; _oz0 = _cz * _step * 2f - half;
        _go.transform.position = new Vector3(_ox0, y, _oz0);
        _go.transform.localScale = new Vector3(_step, 1f, _step);
    }

    static void Components()
    {
        if (float.IsNaN(_baseAng))
        {
            _baseAng = float.IsNaN(Wind.Base) ? Wind.Angle : Wind.Base;
            var rnd = new System.Random();
            for (int c = 0; c < Comps; c++)
            {
                WAng[c] = CAng[c] + ((float)rnd.NextDouble() - 0.5f) * 0.22f;
                WLen[c] = CLen[c] * (0.88f + 0.24f * (float)rnd.NextDouble());
                CPh[c] = (float)rnd.NextDouble() * 2f * MathF.PI;
            }
        }
        float wind = Wind.Angle, sum = 0f;
        for (int c = 0; c < Comps; c++)
        {
            float a = _baseAng + WAng[c];
            Dx[c] = MathF.Cos(a); Dz[c] = MathF.Sin(a);
            K[c] = 2f * MathF.PI / (WLen[c] * Len);
            Om[c] = MathF.Sqrt(G * K[c]) * Speed;
            // Waves running with the wind are fed by it; the others are the swell left from before.
            float al = MathF.Max(0f, MathF.Cos(a - wind));
            U[c] = CW[c] * (0.35f + 0.65f * al * al);
            sum += U[c];
        }
        float top = Calm + Breeze + Rough, kept = 0f;
        for (int c = 0; c < Comps; c++)
        {
            // Waves too short for the grid's cells are left out (they would only flicker), the others carry the sea.
            U[c] *= Mathf.Clamp01((WLen[c] * Len / _step - 2.5f) / 1.5f);
            kept += U[c];
        }
        for (int c = 0; c < Comps; c++)
        {
            U[c] /= MathF.Max(kept, 1e-4f);
            // Steeper crests the higher the sea, never folding over.
            Q[c] = Choppy / (K[c] * top);
        }
    }

    // How high the sea runs at each corner: the wind, storms near, the shore, the edge of the sheet.
    static void Amplitudes(float t, float ox, float oz)
    {
        int w = _n + 1;
        float calm = Calm + Breeze * Mathf.Clamp01((Wind.Strength - 0.12f) / 0.55f);
        if (Force > 0f) calm = Force;
        float half = _n * _step * 0.5f, edge = half * 0.35f;
        Span<float> sx = stackalloc float[8], sz = stackalloc float[8], sr = stackalloc float[8], sk = stackalloc float[8];
        int ns = 0;
        foreach (var c in Thunder.Cells)
        {
            if (ns >= 8) break;
            float k = c.Grown(t) * c.Power * (c.Thunder ? 1f : 0.45f);
            if (k <= 0.01f) continue;
            var o = c.Centre(t);
            float ddx = o.x - (ox + half), ddz = o.z - (oz + half);
            if (MathF.Sqrt(ddx * ddx + ddz * ddz) > c.Radius * 1.4f + half * 1.5f) continue;
            sx[ns] = o.x; sz[ns] = o.z; sr[ns] = c.Radius; sk[ns] = k; ns++;
        }
        _maxAmp = 0f;
        for (int j = 0; j < w; j++)
        {
            float z = oz + j * _step, ez = MathF.Min(j * _step, half * 2f - j * _step);
            for (int i = 0; i < w; i++)
            {
                float x = ox + i * _step, ex = MathF.Min(i * _step, half * 2f - i * _step);
                float e = Mathf.Clamp01(MathF.Min(ex, ez) / edge);
                e = e * e * (3f - 2f * e);
                float storm = 0f;
                for (int s = 0; s < ns; s++)
                {
                    float dx = x - sx[s], dz = z - sz[s], u = MathF.Sqrt(dx * dx + dz * dz) / sr[s];
                    float g = sk[s] * (1f - Mathf.Clamp01((u - 0.5f) / 0.8f));
                    if (g > storm) storm = g;
                }
                float sh = Mathf.Clamp01((Shore(x, z) - ShoreIn) / (ShoreOut - ShoreIn));
                sh = sh * sh * (3f - 2f * sh);
                // Stretches of higher and lower sea drifting slowly, as the wind gusts over the water.
                float mod = 1f + Vary * (2f * Noise.Perlin(x * 0.022f + t * 0.013f, z * 0.022f - t * 0.009f) - 1f);
                float am = (calm + Rough * storm) * mod * sh * e;
                _amp[j * w + i] = am;
                if (am > _maxAmp) _maxAmp = am;
            }
        }
    }

    static void Colour(float t)
    {
        Components();
        Light();
        int w = _n + 1;
        float ox = _ox0, oz = _oz0;
        Amplitudes(t, ox, oz);
        _t = t;
        Span<float> cs = stackalloc float[Comps], sn = stackalloc float[Comps], cd = stackalloc float[Comps], sd = stackalloc float[Comps];
        for (int c = 0; c < Comps; c++) { float d = K[c] * Dx[c] * _step; cd[c] = MathF.Cos(d); sd[c] = MathF.Sin(d); }
        for (int j = 0; j < w; j++)
        {
            float z = oz + j * _step;
            for (int c = 0; c < Comps; c++)
            {
                float th = K[c] * (Dx[c] * ox + Dz[c] * z) - Om[c] * t + CPh[c];
                cs[c] = MathF.Cos(th); sn[c] = MathF.Sin(th);
            }
            for (int i = 0; i < w; i++)
            {
                float hx = 0f, hz = 0f, hy = 0f, jxx = 0f, jzz = 0f, jxz = 0f;
                for (int c = 0; c < Comps; c++)
                {
                    float qa = Q[c] * U[c], co = cs[c], si = sn[c];
                    hx += qa * Dx[c] * co; hz += qa * Dz[c] * co; hy += U[c] * si;
                    float qk = qa * K[c] * si;
                    jxx += qk * Dx[c] * Dx[c]; jzz += qk * Dz[c] * Dz[c]; jxz += qk * Dx[c] * Dz[c];
                    float nc = co * cd[c] - si * sd[c];
                    sn[c] = si * cd[c] + co * sd[c];
                    cs[c] = nc;
                }
                int k = j * w + i;
                float a = _amp[k];
                _px[k] = i * _step + a * hx; _pz[k] = j * _step + a * hz; _py[k] = a * hy;
                _jac[k] = (1f - a * jxx) * (1f - a * jzz) - a * a * jxz * jxz;
                // How high on the wave (for white caps), before the sea's height there.
                _crest[k] = hy;
            }
        }
        int o = 0;
        _capCount = 0;
        for (int j = 0; j < _n; j++)
            for (int i = 0; i < _n; i++)
            {
                int a = j * w + i, b = a + 1, c = a + w + 1, d = a + w;
                int ix = 2 * _cx - _n / 2 + i, iz = 2 * _cz - _n / 2 + j;
                if (((i + j) & 1) == 0) { Facet(ref o, a, c, b, ox, oz, ix, iz, 0); Facet(ref o, a, d, c, ox, oz, ix, iz, 1); }
                else { Facet(ref o, a, d, b, ox, oz, ix, iz, 0); Facet(ref o, b, d, c, ox, oz, ix, iz, 1); }
            }
        _caps = _capCount;
        unsafe { fixed (Color* p = _c) Buffer.MemoryCopy(p, (void*)(_gc.Pointer + 4 * IntPtr.Size), _c.Length * 16L, _c.Length * 16L); }
        _mesh.colors = _gc;
    }

    static void Light()
    {
        Tube.Light.Refresh();
        var cam = View.Cam;
        _eye = cam != null ? (Vector3)cam.transform.position : new Vector3(View.Focus.x, 40f, View.Focus.z);
        _toSun = Tube.Light.ToSun;
        _sunC = Tube.Light.SunColour;
        _night = Day.NightLevel;
        float storm = Sky.StormLevel, cloud = Sky.CloudLevel;
        float high = Mathf.Clamp01(_toSun.y * 4f + 0.2f);
        // Daylight on the facets: the sun's own strength (weaker low down, at night only the moon), less under storms.
        _lightK = Mathf.Lerp(1f, 0.22f, _night) * (1f - 0.55f * storm) * high;
        // The sun itself in the water: not through cloud, not from below the horizon.
        _glintK = Mathf.Clamp01(_toSun.y / 0.05f) * (1f - Mathf.Clamp01(cloud * 1.2f)) * (1f - storm) * Mathf.Lerp(1f, 0.25f, _night)
            * (1f - 0.7f * Mathf.Clamp01((_toSun.y - 0.5f) / 0.35f));
        // The sky the faces mirror: pale blue by day, warm low down, grey under storms, dark blue at night.
        var day = Color.Lerp(new Color(0.72f, 0.84f, 0.97f), new Color(0.62f, 0.66f, 0.7f), Mathf.Max(cloud, storm));
        float low = 1f - Mathf.Clamp01(_toSun.y / 0.4f);
        day = Color.Lerp(day, new Color(day.r * 0.5f + _sunC.r * 0.5f, day.g * 0.5f + _sunC.g * 0.45f, day.b * 0.5f + _sunC.b * 0.35f), low * (1f - _night));
        _skyC = Color.Lerp(day * (1f - 0.35f * storm), new Color(0.08f, 0.12f, 0.2f), _night);
        _skyLum = 0.3f * _skyC.r + 0.55f * _skyC.g + 0.15f * _skyC.b;
        // About how bright the sea is on screen, so that a darker face takes away as much as a lighter one adds and
        // the sheet as a whole neither lightens nor darkens the sea (its edge would show).
        _seaLum = 0.45f * Mathf.Lerp(1f, 0.1f, _night) * (1f - 0.45f * storm);
        // Never harsh: no face much lighter or darker than the sea round it, least of all at night and in the rain.
        // The sun high up shows the facets least (it lights them all alike, and from above they mirror the same sky),
        // so more there.
        float noon = Mathf.Clamp01((_toSun.y - 0.35f) / 0.4f);
        // Seen from far the facets are bigger and only the longer waves are left, gentler in slope: a little more there.
        _gain = (1f + Boost * noon) * MathF.Min(1.8f, 1f + 0.3f * (_step - 1f));
        _lumMax = 0.14f * (1f + 0.3f * noon) * Mathf.Lerp(1f, 0.25f, _night) * (1f - 0.4f * storm);
        _darkMax = Mathf.Lerp(0.42f, 0.2f, _night) * (1f - 0.35f * storm);
    }

    static void Facet(ref int o, int a, int b, int c, float ox, float oz, int ix, int iz, int tri)
    {
        float ax = _px[a], ay = _py[a], az = _pz[a];
        float ux = _px[b] - ax, uy = _py[b] - ay, uz = _pz[b] - az, vx = _px[c] - ax, vy = _py[c] - ay, vz = _pz[c] - az;
        float nx = uy * vz - uz * vy, ny = uz * vx - ux * vz, nz = ux * vy - uy * vx;
        float nl = 1f / MathF.Sqrt(nx * nx + ny * ny + nz * nz + 1e-12f);
        nx *= nl; ny *= nl; nz *= nl;
        float amp = (_amp[a] + _amp[b] + _amp[c]) * (1f / 3f);
        Color col = default;
        if (amp > 0.004f)
        {
            // From the eye to the middle of the face.
            float mx = ox + (ax + _px[b] + _px[c]) * (1f / 3f) - _eye.x, my = _oy - _eye.y, mz = oz + (az + _pz[b] + _pz[c]) * (1f / 3f) - _eye.z;
            float ml = 1f / MathF.Sqrt(mx * mx + my * my + mz * mz);
            mx *= ml; my *= ml; mz *= ml;
            // Turned to the sun or away from it, against flat water; turned away from the eye (it then mirrors more of
            // the sky) or towards it. Both only as far as the face is tilted, so over a wave they even out.
            float dSun = nx * _toSun.x + ny * _toSun.y + nz * _toSun.z - _toSun.y;
            float dEye = -(mx * nx + my * ny + mz * nz) + my;
            float sun = dSun * Lit * _lightK * _gain, sky = -dEye * Mirror * _skyLum * _gain;
            float lum = Math.Clamp(sun + sky, -_lumMax, _lumMax), r = 0f, gr = 0f, bl = 0f, dark = 0f;
            if (lum > 0f)
            {
                // Lit by the sun's colour or the sky's, as the two shares go.
                float ws = MathF.Max(0f, sun), wk = MathF.Max(0f, sky), wt = 1f / (ws + wk + 1e-5f);
                r = lum * (_sunC.r * ws + _skyC.r / MathF.Max(0.05f, _skyLum) * 0.6f * wk) * wt;
                gr = lum * (_sunC.g * ws + _skyC.g / MathF.Max(0.05f, _skyLum) * 0.6f * wk) * wt;
                bl = lum * (_sunC.b * ws + _skyC.b / MathF.Max(0.05f, _skyLum) * 0.6f * wk) * wt;
            }
            else dark = MathF.Min(_darkMax, -lum / _seaLum);
            // The sun mirrored in the face.
            float rvn = mx * nx + my * ny + mz * nz;
            float rx = mx - 2f * rvn * nx, ry = my - 2f * rvn * ny, rz = mz - 2f * rvn * nz;
            float rs = rx * _toSun.x + ry * _toSun.y + rz * _toSun.z, g = 0f;
            if (rs > 1f - GlintW) { g = (rs - (1f - GlintW)) / GlintW; g *= g; }
            if (g > 0f && _glintK > 0f)
            {
                // Glitter, not a sheet: only some faces flash, each for a moment, and none burns white.
                uint gh = (uint)ix * 2654435761u ^ (uint)iz * 40503u ^ (uint)(tri + 7) * 2246822519u;
                gh ^= gh >> 15; gh *= 0x2c1b3c6du; gh ^= gh >> 12;
                float p1 = (gh & 0xffff) / 65536f, p2 = (gh >> 16) / 65536f;
                float tw = 0.5f + 0.5f * MathF.Sin(_t * (5f + 4f * p2) + p1 * 40f);
                tw = p1 < Sparkle ? tw * tw * tw * tw : 0f;
                float sg = MathF.Min(GlintMax, g * Glint * _glintK * tw);
                r += _sunC.r * sg; gr += _sunC.g * sg; bl += _sunC.b * sg;
            }
            // White caps: only in a sea high enough to break (a storm near), only on faces high on the steepest crests,
            // only on some faces (each its own, so they come small and broken), each fading in and out over a few seconds.
            float cap = 0f, gate = Mathf.Clamp01((amp - FoamMin) / 0.25f);
            if (gate > 0f)
            {
                uint hsh = (uint)ix * 73856093u ^ (uint)iz * 19349663u ^ (uint)(tri + 1) * 83492791u;
                hsh ^= hsh >> 13; hsh *= 0x5bd1e995u; hsh ^= hsh >> 15;
                float h1 = (hsh & 0xffff) / 65536f, h2 = ((hsh >> 16) & 0xff) / 256f, h3 = (hsh >> 24) / 256f;
                if (h1 < gate * Density)
                {
                    float hAvg = (_crest[a] + _crest[b] + _crest[c]) * (1f / 3f);
                    float crest = Mathf.Clamp01((hAvg - CapAt) / 0.3f);
                    crest *= crest * (3f - 2f * crest);
                    float jac = (_jac[a] + _jac[b] + _jac[c]) * (1f / 3f);
                    float steep = Mathf.Clamp01((FoamJ - jac) / 0.3f);
                    float life = 0.5f + 0.5f * MathF.Sin(_t * (2f * MathF.PI / (3.5f + 3f * h2)) + h3 * 2f * MathF.PI);
                    life = Mathf.Clamp01((life - 0.3f) / 0.5f);
                    life *= life * (3f - 2f * life);
                    cap = crest * (0.6f + 0.4f * steep) * life * Cap;
                }
            }
            if (cap > 0.01f)
            {
                float lw = 0.35f + 0.65f * Mathf.Lerp(1f, 0.15f, _night);
                r = r * (1f - cap) + lw * cap; gr = gr * (1f - cap) + lw * cap; bl = bl * (1f - cap) + lw * 1.02f * cap;
                dark = dark * (1f - cap) + cap;
                _capCount++;
            }
            r *= _fade; gr *= _fade; bl *= _fade; dark *= _fade;
            // The sheet's shader draws colour times cover over the sea dimmed by cover squared.
            float al = MathF.Sqrt(Mathf.Clamp01(dark));
            if (r + gr + bl > 0.003f && al < 0.12f) al = 0.12f;
            if (al > 0.001f) { float inv = 1f / al; col = new Color(r * inv, gr * inv, bl * inv, al); }
        }
        _c[o] = col; _c[o + 1] = col; _c[o + 2] = col;
        o += 3;
    }

    // Distance to the nearest land, on a 1-unit grid over the map (two chamfer passes).
    static bool Field()
    {
        var c = Sky.MapCentre;
        float r = Sky.MapRadius + 24f;
        _sw = _sh = (int)(2f * r) + 1;
        _sx = c.x - r; _sz = c.z - r;
        var d = new float[_sw * _sh];
        const float Big = 99f;
        bool land = false;
        for (int j = 0; j < _sh; j++)
            for (int i = 0; i < _sw; i++)
            {
                var p = new Vector3(_sx + i + 0.5f, 0f, _sz + j + 0.5f);
                bool on = Ground.At(p) != null && Ground.Height(p, out _, out _);
                d[j * _sw + i] = on ? 0f : Big;
                land |= on;
            }
        const float D1 = 1f, D2 = 1.4142f;
        for (int j = 0; j < _sh; j++)
            for (int i = 0; i < _sw; i++)
            {
                int k = j * _sw + i;
                float v = d[k];
                if (i > 0) v = MathF.Min(v, d[k - 1] + D1);
                if (j > 0)
                {
                    v = MathF.Min(v, d[k - _sw] + D1);
                    if (i > 0) v = MathF.Min(v, d[k - _sw - 1] + D2);
                    if (i < _sw - 1) v = MathF.Min(v, d[k - _sw + 1] + D2);
                }
                d[k] = v;
            }
        for (int j = _sh - 1; j >= 0; j--)
            for (int i = _sw - 1; i >= 0; i--)
            {
                int k = j * _sw + i;
                float v = d[k];
                if (i < _sw - 1) v = MathF.Min(v, d[k + 1] + D1);
                if (j < _sh - 1)
                {
                    v = MathF.Min(v, d[k + _sw] + D1);
                    if (i < _sw - 1) v = MathF.Min(v, d[k + _sw + 1] + D2);
                    if (i > 0) v = MathF.Min(v, d[k + _sw - 1] + D2);
                }
                d[k] = v;
            }
        _shore = d;
        return land;
    }

    static float Shore(float x, float z)
    {
        if (_shore == null) return 99f;
        int i = (int)(x - _sx), j = (int)(z - _sz);
        if ((uint)i >= (uint)_sw || (uint)j >= (uint)_sh) return 99f;
        return _shore[j * _sw + i];
    }

    public static void Off()
    {
        if (_go != null) _go.SetActive(false);
        _shown = false;
        _showT = -1f; _fade = 0f;
    }

    public static void Clear()
    {
        Off();
        _sea = null; _y = float.NaN; _shore = null; _baseAng = float.NaN; _hasLand = false;
        _cx = _cz = int.MinValue;
    }

    public static string Describe() =>
        $"Sea swell {(_shown ? "on" : "off")}: {Ms:0.00} ms a frame, {_n}x{_n} step {_step}, highest {_maxAmp:0.00} ({_caps} white-cap faces), force {Force}, calm {Calm} breeze {Breeze} rough {Rough} len {Len} speed {Speed} choppy {Choppy}, lit {Lit} mirror {Mirror} glint {Glint}/{GlintW} cap {Cap} at {CapAt}/{FoamJ} min {FoamMin} density {Density}, vary {Vary} boost {Boost} gain {_gain:0.00}, light {_lightK:0.00} glint {_glintK:0.00}, wind {Wind.Strength:0.00} at {Wind.Angle:0.00} base {_baseAng:0.00}, view height {View.Height:0}";

    // The game's sea: its material's every property (test).
    public static void Probe(string dir)
    {
        var sb = new StringBuilder();
        MeshRenderer game = null;
        foreach (var r in Object.FindObjectsOfType<MeshRenderer>())
            if (r.name == "water" && r.sharedMaterial != null && r.sharedMaterial.shader.name.Contains("Water")) { game = r; break; }
        if (game == null) { Plugin.L.LogInfo("Sea: no water found."); return; }
        var m = game.sharedMaterial;
        sb.AppendLine($"water '{game.name}' at {game.transform.position} layer {game.gameObject.layer} receive {game.receiveShadows} cast {game.shadowCastingMode}");
        sb.AppendLine($"material '{m.name}' shader '{m.shader.name}' queue {m.renderQueue} keywords {string.Join(" ", m.shaderKeywords)}");
        var sh = m.shader;
        for (int i = 0; i < sh.GetPropertyCount(); i++)
        {
            string pn = sh.GetPropertyName(i);
            var pt = sh.GetPropertyType(i);
            string val = pt switch
            {
                ShaderPropertyType.Float or ShaderPropertyType.Range => m.GetFloat(pn).ToString(System.Globalization.CultureInfo.InvariantCulture),
                ShaderPropertyType.Color => m.GetColor(pn).ToString(),
                ShaderPropertyType.Vector => m.GetVector(pn).ToString(),
                _ => m.GetTexture(pn)?.name ?? "null",
            };
            sb.AppendLine($"  {pn} ({pt}) = {val}");
        }
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "sea.txt"), sb.ToString());
        Plugin.L.LogInfo("Sea probe written.");
    }
}
