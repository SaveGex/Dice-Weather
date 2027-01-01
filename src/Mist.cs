using System;
using System.Collections.Generic;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;
using UV2 = UnityEngine.Vector2;
using UV3 = UnityEngine.Vector3;

namespace Weather;

// Fog as it looks from the game's camera, near or far: a soft white sheet lying on the sea and the low ground, drawn as
// a few see-through layers stacked up to its rolling top. The layers below the ground are hidden by it, so the fog is
// thickest over the water and in low places, thin on high ground, and tall things (towers, tree tops) stand out of it.
// The sheet is a grid round the view: how thick it is at each point comes from the round's banks (drifting with the
// wind) and a thin film between them; a cloudy texture drifting through it gives it its wisps. HDRP's own fog only
// greys the distance: worked out in slices from the camera it showed rings over the sea, and none from high up.
internal static class Mist
{
    public struct Part { public Vector3 At; public float A, B, Cos, Sin; }

    const int N = 48, Layers = 7, PerLayer = N * N;
    static readonly UV3[] V = new UV3[PerLayer * Layers];
    static readonly Color[] C = new Color[PerLayer * Layers];
    static readonly UV2[] U = new UV2[PerLayer * Layers];
    static readonly float[] Thick = new float[PerLayer], Top = new float[PerLayer];
    static Il2CppStructArray<UV3> _gv;
    static Il2CppStructArray<Color> _gc;
    static Il2CppStructArray<UV2> _gu;
    static GameObject _go;
    static Mesh _mesh;
    static Material _mat;
    static Texture2D _tex;
    static bool _broken;
    static float _next;
    public static float Cover = 0.9f, Height = 2.3f, Film = 0.3f, Bright = 1.35f;
    public static float Shown { get; private set; }

    // The see-through material with the fog's own texture (the rain's has a plain white one).
    public static Material Mat()
    {
        if (_mat != null) return _mat;
        var src = Tube.Mat();
        if (src == null) return null;
        _mat = new Material(src) { name = "dice-weather-fog-sheet", renderQueue = 2990 };
        _mat.hideFlags = HideFlags.HideAndDontSave;
        _mat.SetTexture("_MainTex", Texture());
        return _mat;
    }

    // A tiling cloudy texture, white with the density in alpha (premultiplied, as the shader wants it).
    static Texture2D Texture()
    {
        if (_tex != null) return _tex;
        const int n = 256;
        var px = new Color[n * n];
        for (int y = 0; y < n; y++)
            for (int x = 0; x < n; x++)
            {
                float v = 0f, amp = 0.5f, sum = 0f;
                for (int o = 0; o < 4; o++)
                {
                    int period = 4 << o;
                    v += amp * Tiled(x * period / (float)n, y * period / (float)n, period, o * 17 + 3);
                    sum += amp;
                    amp *= 0.55f;
                }
                v /= sum;
                float d = Mathf.SmoothStep(0f, 1f, Mathf.Clamp01((v - 0.3f) / 0.45f));
                float a = 0.18f + 0.82f * d;
                px[y * n + x] = new Color(a, a, a, a);
            }
        _tex = new Texture2D(n, n, TextureFormat.RGBA32, true, false) { name = "dice-weather-fog-texture", wrapMode = TextureWrapMode.Repeat, filterMode = FilterMode.Trilinear };
        _tex.hideFlags = HideFlags.HideAndDontSave;
        _tex.SetPixels(px);
        _tex.Apply(true);
        return _tex;
    }

    // Value noise that repeats every `period` cells.
    static float Tiled(float x, float y, int period, int seed)
    {
        int xi = (int)Math.Floor(x), yi = (int)Math.Floor(y);
        float fx = x - xi, fy = y - yi;
        fx = fx * fx * (3f - 2f * fx); fy = fy * fy * (3f - 2f * fy);
        float a = Hash(xi, yi, period, seed), b = Hash(xi + 1, yi, period, seed), c = Hash(xi, yi + 1, period, seed), d = Hash(xi + 1, yi + 1, period, seed);
        return Mathf.Lerp(Mathf.Lerp(a, b, fx), Mathf.Lerp(c, d, fx), fy);
    }

    static float Hash(int x, int y, int period, int seed)
    {
        x = ((x % period) + period) % period; y = ((y % period) + period) % period;
        uint h = (uint)(x * 374761393 + y * 668265263 + seed * 2246822519u);
        h = (h ^ (h >> 13)) * 1274126177u;
        h ^= h >> 16;
        return (h & 0xffffff) / (float)0xffffff;
    }

    static bool Ready()
    {
        if (_broken) return false;
        if (_go != null) return true;
        try
        {
            var mat = Mat();
            if (mat == null) { _broken = true; return false; }
            _go = new GameObject("dice-weather-fog-sheet");
            Object.DontDestroyOnLoad(_go);
            _mesh = new Mesh { name = "dice-weather-fog-sheet", indexFormat = IndexFormat.UInt32 };
            _mesh.MarkDynamic();
            int nv = PerLayer * Layers;
            _gv = new Il2CppStructArray<UV3>(nv);
            _gc = new Il2CppStructArray<Color>(nv);
            _gu = new Il2CppStructArray<UV2>(nv);
            var tris = new int[(N - 1) * (N - 1) * 6 * Layers];
            int o = 0;
            // Bottom layer first: seen from above, each layer is drawn over the ones below it.
            for (int k = 0; k < Layers; k++)
                for (int j = 0; j < N - 1; j++)
                    for (int i = 0; i < N - 1; i++)
                    {
                        int b = k * PerLayer + j * N + i;
                        tris[o++] = b; tris[o++] = b + N; tris[o++] = b + N + 1;
                        tris[o++] = b; tris[o++] = b + N + 1; tris[o++] = b + 1;
                    }
            _mesh.vertices = _gv; _mesh.colors = _gc; _mesh.uv = _gu;
            _mesh.triangles = new Il2CppStructArray<int>(tris);
            _mesh.bounds = new Bounds(UV3.zero, UV3.one * 5000f);
            _go.AddComponent<MeshFilter>().sharedMesh = _mesh;
            var r = _go.AddComponent<MeshRenderer>();
            r.sharedMaterial = mat;
            r.shadowCastingMode = ShadowCastingMode.Off;
            r.receiveShadows = false;
            return true;
        }
        catch (Exception e) { _broken = true; Plugin.Report("fog sheet", e); return false; }
    }

    // amount: how thick the fog is now (0..1); parts: the banks, already where the wind has carried them; film: how
    // thick the fog is between them.
    public static void Frame(float t, float amount, List<Part> parts, float film)
    {
        Shown = amount;
        if (amount <= 0.002f)
        {
            if (_go != null && _go.activeSelf) _go.SetActive(false);
            return;
        }
        if (!Ready()) return;
        if (!_go.activeSelf) _go.SetActive(true);
        // The fog changes slowly and the grid is fixed to the world (its edge well off the screen): twenty times a
        // second is plenty. The texture's drift in between is smooth (it is the material's).
        var d = Sky.Drift;
        _mat.mainTextureOffset = new UV2(-d.x * t * 0.0022f, -d.z * t * 0.0022f);
        if (Time.unscaledTime < _next) return;
        _next = Time.unscaledTime + 0.05f;
        var cam = View.Cam;
        Vector3 camPos = cam != null ? (Vector3)cam.transform.position : View.Focus + Vector3.up * 30f;
        // The grid covers the view and a margin, in steps that only change by quarter octaves (so it does not crawl
        // while zooming).
        float half = Mathf.Clamp(View.Height * 1.3f + 12f, 30f, 170f);
        float cell = 2f * half / (N - 1);
        cell = (float)Math.Pow(2.0, Math.Ceiling(Math.Log(cell, 2.0) * 4.0) / 4.0);
        half = cell * (N - 1) * 0.5f;
        var f = View.Focus;
        float ox = Mathf.Floor(f.x / cell) * cell - half, oz = Mathf.Floor(f.z / cell) * cell - half;
        float drift = t * 0.012f;
        for (int j = 0; j < N; j++)
        {
            float z = oz + j * cell;
            for (int i = 0; i < N; i++)
            {
                float x = ox + i * cell;
                // Ragged outlines: the distance into a bank wavers along its edge.
                float rag = 0.8f + 0.4f * Noise.Perlin(x * 0.11f + 5.3f, z * 0.11f - drift * 3f);
                float clear = 1f;
                foreach (var p in parts)
                {
                    float dx = x - p.At.x, dz = z - p.At.z;
                    float lx = (dx * p.Cos + dz * p.Sin) / p.A, lz = (-dx * p.Sin + dz * p.Cos) / p.B;
                    float r2 = (lx * lx + lz * lz) * rag * rag;
                    if (r2 >= 1f) continue;
                    float r = Mathf.Sqrt(r2), e = 1f - Mathf.Clamp01((r - 0.3f) / 0.7f);
                    clear *= 1f - e * e * (3f - 2f * e);
                }
                float bank = 1f - clear;
                float thin = film * Noise.Perlin(x * 0.035f + 1.7f, z * 0.035f + 9.1f);
                int q = j * N + i;
                Thick[q] = Mathf.Max(bank, thin);
                // A rolling top, higher where the bank is thick.
                Top[q] = Height * (0.55f + 0.75f * Noise.Perlin(x * 0.06f + 3.3f, z * 0.06f + drift)) * (0.55f + 0.45f * Thick[q]);
            }
        }
        Tube.Light.Refresh();
        // Lit from above: near white by day, warm at a low sun, grey-blue at night; brighter on top.
        var sky = Tube.Light.Shade(Vector3.up) * Bright;
        float night = Day.NightLevel;
        var tint = Color.Lerp(new Color(sky.r * 0.97f, sky.g * 0.99f, sky.b * 1.03f), new Color(0.2f, 0.25f, 0.34f), night * 0.6f);
        float flash = Haze.FlashLevel;
        if (flash > 0f) tint += new Color(0.5f, 0.55f, 0.65f) * flash;
        float baseY = Ground.WaterLevel + 0.06f;
        for (int k = 0; k < Layers; k++)
        {
            float h = k / (Layers - 1f);
            // Each layer a little less dense than the one under it, the top one a faint veil.
            float w = Cover * amount * Mathf.Pow(1f - h * 0.85f, 1.4f);
            float lift = 0.9f + 0.18f * h;
            var lt = new Color(Mathf.Min(1.3f, tint.r * lift), Mathf.Min(1.3f, tint.g * lift), Mathf.Min(1.3f, tint.b * lift));
            float us = 1f / (21f + 2.7f * k), uo = 31.7f * k, vo = 17.3f * k;
            int b = k * PerLayer;
            for (int j = 0; j < N; j++)
            {
                float z = oz + j * cell;
                float ej = Mathf.Min(j, N - 1 - j);
                for (int i = 0; i < N; i++)
                {
                    float x = ox + i * cell;
                    int q = j * N + i, vi = b + q;
                    float y = baseY + Top[q] * h;
                    V[vi] = new UV3(x, y, z);
                    U[vi] = new UV2((x + uo) * us, (z + vo) * us);
                    float edge = Mathf.Clamp01(Mathf.Min(Mathf.Min(i, N - 1 - i), ej) / (N * 0.14f));
                    float dx = x - camPos.x, dy = y - camPos.y, dz = z - camPos.z;
                    float near = Mathf.Clamp01((dx * dx + dy * dy + dz * dz - 9f) / 40f);
                    float c = w * Thick[q] * edge * near;
                    float a = Mathf.Sqrt(Mathf.Clamp01(c));
                    C[vi] = new Color(lt.r * a, lt.g * a, lt.b * a, a);
                }
            }
        }
        Tube.Copy(V, _gv); Tube.Copy(C, _gc); CopyUv(U, _gu);
        _mesh.vertices = _gv; _mesh.colors = _gc; _mesh.uv = _gu;
    }

    static unsafe void CopyUv(UV2[] from, Il2CppStructArray<UV2> to)
    {
        fixed (UV2* src = from) Buffer.MemoryCopy(src, (void*)(to.Pointer + 4 * IntPtr.Size), from.Length * 8L, from.Length * 8L);
    }

    public static void Clear()
    {
        if (_go != null) Object.Destroy(_go);
        if (_mesh != null) Object.Destroy(_mesh);
        _go = null; _mesh = null;
        Shown = 0f;
    }
}
