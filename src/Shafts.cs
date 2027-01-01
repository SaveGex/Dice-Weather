using System;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;
using UV2 = UnityEngine.Vector2;
using UV3 = UnityEngine.Vector3;

namespace Weather;

// Rain seen from afar: grey streaky curtains hanging from a storm's base down to the land or the sea, slanting with the
// wind the drops fall through (their tops upwind of where they land, the lower part blown a little further), coming and
// going as the rain under the storm gusts, lit up by its lightning, and a misty splash where they meet the ground.
// Close to the camera they fade out and the drops themselves (see Rain) are the rain; from far up, where single drops
// are lost, the curtains are. They are drawn facing the camera around their slant, so from the game's camera, oblique
// or straight down, each shows as a band from the cloud to the ground.
internal static class Shafts
{
    const int MaxCurtains = 80, Rows = 8, Cols = 4, PerCurtain = Rows * Cols;
    const int MaxPools = 8, PoolN = 7, PerPool = PoolN * PoolN;
    static readonly float[] RowAt = { 0f, 0.03f, 0.09f, 0.22f, 0.42f, 0.64f, 0.84f, 1f };
    static readonly UV3[] V = new UV3[MaxCurtains * PerCurtain];
    static readonly Color[] C = new Color[MaxCurtains * PerCurtain];
    static readonly UV2[] U = new UV2[MaxCurtains * PerCurtain];
    static readonly UV3[] PV = new UV3[MaxPools * PerPool];
    static readonly Color[] PC = new Color[MaxPools * PerPool];
    static readonly UV2[] PU = new UV2[MaxPools * PerPool];
    static Il2CppStructArray<UV3> _gv, _gpv;
    static Il2CppStructArray<Color> _gc, _gpc;
    static Il2CppStructArray<UV2> _gu, _gpu;
    static GameObject _go, _poolGo;
    static Mesh _mesh, _poolMesh;
    static Material _mat;
    static Texture2D _tex;
    static bool _broken, _shown;
    public static float Cover = 0.85f, Spray = 0.3f, NearFade = 26f;
    public static int Drawn { get; private set; }

    // Vertical streaks of rain, some heavier than others, tiling up and down.
    static Texture2D Texture()
    {
        if (_tex != null) return _tex;
        const int w = 64, h = 256;
        var px = new float[w * h];
        var r = new System.Random(4242);
        for (int x = 0; x < w; x++)
        {
            float col = 0.35f + 0.65f * (float)r.NextDouble();
            // Streaks along the column: bright runs fading at both ends, a few to each column.
            for (int s = 0; s < 5; s++)
            {
                int start = r.Next(h), len = 30 + r.Next(110);
                float k = col * (0.5f + 0.5f * (float)r.NextDouble());
                for (int i = 0; i < len; i++)
                {
                    float f = Mathf.Sin(i / (float)len * Mathf.PI);
                    int y = (start + i) % h;
                    px[y * w + x] = Mathf.Max(px[y * w + x], k * f);
                }
            }
        }
        var outPx = new Color[w * h];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                // A little wider than one texel, and a haze between the streaks so the curtain reads as one veil.
                float v = px[y * w + x] * 0.6f + 0.2f * (px[y * w + (x + 1) % w] + px[y * w + (x + w - 1) % w]);
                float a = Mathf.Clamp01(0.28f + 0.72f * v);
                outPx[y * w + x] = new Color(a, a, a, a);
            }
        _tex = new Texture2D(w, h, TextureFormat.RGBA32, true, false) { name = "dice-weather-rain-curtain", wrapMode = TextureWrapMode.Repeat, filterMode = FilterMode.Trilinear };
        _tex.hideFlags = HideFlags.HideAndDontSave;
        _tex.SetPixels(outPx);
        _tex.Apply(true);
        return _tex;
    }

    static bool Ready()
    {
        if (_broken) return false;
        if (_go != null) return true;
        try
        {
            var src = Tube.Mat();
            var mist = Mist.Mat();
            if (src == null || mist == null) { _broken = true; return false; }
            _mat = new Material(src) { name = "dice-weather-rain-curtain", renderQueue = 2995 };
            _mat.hideFlags = HideFlags.HideAndDontSave;
            _mat.SetTexture("_MainTex", Texture());
            _go = Make("dice-weather-rain-curtains", _mat, MaxCurtains, Rows, Cols, out _mesh, out _gv, out _gc, out _gu);
            _poolGo = Make("dice-weather-rain-splash", mist, MaxPools, PoolN, PoolN, out _poolMesh, out _gpv, out _gpc, out _gpu);
            return true;
        }
        catch (Exception e) { _broken = true; Plugin.Report("rain curtains", e); return false; }
    }

    static GameObject Make(string name, Material mat, int count, int rows, int cols, out Mesh mesh, out Il2CppStructArray<UV3> gv, out Il2CppStructArray<Color> gc, out Il2CppStructArray<UV2> gu)
    {
        var go = new GameObject(name);
        Object.DontDestroyOnLoad(go);
        mesh = new Mesh { name = name, indexFormat = IndexFormat.UInt32 };
        mesh.MarkDynamic();
        int per = rows * cols, nv = count * per;
        gv = new Il2CppStructArray<UV3>(nv); gc = new Il2CppStructArray<Color>(nv); gu = new Il2CppStructArray<UV2>(nv);
        var tris = new int[count * (rows - 1) * (cols - 1) * 6];
        int o = 0;
        for (int c = 0; c < count; c++)
            for (int j = 0; j < rows - 1; j++)
                for (int i = 0; i < cols - 1; i++)
                {
                    int b = c * per + j * cols + i;
                    tris[o++] = b; tris[o++] = b + cols; tris[o++] = b + cols + 1;
                    tris[o++] = b; tris[o++] = b + cols + 1; tris[o++] = b + 1;
                }
        mesh.vertices = gv; mesh.colors = gc; mesh.uv = gu;
        mesh.triangles = new Il2CppStructArray<int>(tris);
        mesh.bounds = new Bounds(UV3.zero, UV3.one * 5000f);
        go.AddComponent<MeshFilter>().sharedMesh = mesh;
        var r = go.AddComponent<MeshRenderer>();
        r.sharedMaterial = mat;
        r.shadowCastingMode = ShadowCastingMode.Off;
        r.receiveShadows = false;
        return go;
    }

    public static void Frame(float t)
    {
        bool any = false;
        if (Plugin.Rain.Value && !Sky.Winter)
            foreach (var c in Thunder.Cells) if (c.Raining(t) > 0.01f) { any = true; break; }
        if (!any)
        {
            if (_shown) { _go.SetActive(false); _poolGo.SetActive(false); _shown = false; }
            Drawn = 0;
            return;
        }
        if (!Ready()) return;
        if (!_shown) { _go.SetActive(true); _poolGo.SetActive(true); _shown = true; }
        var cam = View.Cam;
        Vector3 camPos = cam != null ? (Vector3)cam.transform.position : View.Focus + Vector3.up * 60f;
        Tube.Light.Refresh();
        // Grey water lit by the sky; faint at night but not gone (the night sky lights it a little).
        var sky = Tube.Light.Shade(Vector3.up);
        float night = Day.NightLevel;
        var grey = new Color(sky.r * 0.92f, sky.g * 0.97f, sky.b * 1.06f) * 1.05f;
        grey = Color.Lerp(grey, new Color(0.42f, 0.48f, 0.62f), night * 0.8f);
        float flashAll = Haze.FlashLevel;
        int n = 0, pools = 0;
        float top = Thunder.CloudBase - 1f;
        foreach (var cell in Thunder.Cells)
        {
            float rain = cell.Raining(t) * (0.6f + 0.4f * cell.Power);
            if (rain <= 0.01f) continue;
            var centre = cell.Centre(t);
            float flash = Mathf.Max(cell.Flash, flashAll);
            var tint = grey + new Color(0.55f, 0.6f, 0.72f) * flash;
            var rng = new System.Random(unchecked(cell.Id * 7349 + Sky.Seed));
            float U01() => (float)rng.NextDouble();
            int count = cell.Thunder ? 16 : 9;
            // The wind the drops fall through: the tops lie upwind of where they land.
            var wind = Wind.At(centre, t) * 3f;
            float fallTime = top / 9.5f;
            var slant = new Vector3(wind.x, 0f, wind.z) * (fallTime * 1.3f);
            Vector3 foot = Vector3.zero;
            for (int k = 0; k < count && n < MaxCurtains; k++)
            {
                float ang = U01() * Mathf.PI * 2f, rad = Mathf.Sqrt(U01()) * cell.Radius * 0.72f;
                float width = cell.Radius * (0.26f + 0.26f * U01()), strength = 0.5f + 0.5f * U01(), phase = U01() * 50f, us = U01();
                // Rain under a storm comes in bursts: each curtain thickens and thins on its own.
                float pulse = 0.35f + 0.65f * Mathf.SmoothStep(0f, 1f, Noise.Perlin(t * 0.07f + phase, cell.Id * 1.37f + k));
                float cover = Cover * rain * strength * pulse;
                // Half the slant each way: leaning out from under the cloud downwind, near where the drops land.
                var bottom = centre + new Vector3(Mathf.Cos(ang) * rad, 0f, Mathf.Sin(ang) * rad) + slant * 0.5f;
                bottom.y = Ground.WaterLevel;
                foot += bottom;
                Curtain(n++, bottom, slant, top, width, cover, tint, camPos, us, t);
            }
            if (pools < MaxPools && count > 0)
                Pool(pools++, foot / count, cell.Radius * 0.95f, Spray * rain, tint, camPos, cell.Id);
        }
        for (int i = n * PerCurtain; i < Drawn * PerCurtain; i++) { V[i] = UV3.zero; C[i] = default; }
        Drawn = n;
        for (int i = pools * PerPool; i < MaxPools * PerPool; i++) { PV[i] = UV3.zero; PC[i] = default; }
        // The streaks fall.
        _mat.mainTextureOffset = new UV2(0f, t * 0.9f);
        Tube.Copy(V, _gv); Tube.Copy(C, _gc); CopyUv(U, _gu);
        _mesh.vertices = _gv; _mesh.colors = _gc; _mesh.uv = _gu;
        Tube.Copy(PV, _gpv); Tube.Copy(PC, _gpc); CopyUv(PU, _gpu);
        _poolMesh.vertices = _gpv; _poolMesh.colors = _gpc; _poolMesh.uv = _gpu;
    }

    static void Curtain(int index, Vector3 bottom, Vector3 slant, float top, float width, float cover, Color tint, Vector3 camPos, float u0, float t)
    {
        int b = index * PerCurtain;
        var topAt = bottom - slant + Vector3.up * (top - bottom.y);
        var axis = (topAt - bottom).normalized;
        // The lower part is blown further on: a bow downwind, the foot trailing out from under the cloud.
        var bow = slant * 0.32f;
        for (int j = 0; j < Rows; j++)
        {
            float s = RowAt[j];
            var p = Vector3.Lerp(bottom, topAt, s) + bow * (4f * s * (1f - s));
            var toCam = camPos - p;
            float dist = toCam.magnitude;
            var side = Vector3.Cross(axis, toCam);
            side = side.sqrMagnitude > 1e-6f ? side.normalized : Vector3.right;
            // Wider toward the ground, where the rain spreads out.
            float w = width * (1.5f - 0.7f * s) * 0.5f;
            // Into the cloud at the top, full down to the ground (the splash takes over there).
            float along = Mathf.SmoothStep(0f, 1f, Mathf.Clamp01((1f - s) / 0.22f)) * (s < 0.03f ? 0.75f : 1f);
            float near = Mathf.SmoothStep(0f, 1f, Mathf.Clamp01((dist - NearFade * 0.35f) / NearFade));
            float a = Mathf.Sqrt(Mathf.Clamp01(cover * along * near));
            var mid = new Color(tint.r * a, tint.g * a, tint.b * a, a);
            float v = (p.y + u0 * 37f) / 14f;
            // Across: soft edges round a full middle.
            int r = b + j * Cols;
            V[r] = p - side * w; V[r + 1] = p - side * (w * 0.35f); V[r + 2] = p + side * (w * 0.35f); V[r + 3] = p + side * w;
            C[r] = default; C[r + 1] = mid; C[r + 2] = mid; C[r + 3] = default;
            U[r] = new UV2(u0, v); U[r + 1] = new UV2(u0 + 0.33f, v); U[r + 2] = new UV2(u0 + 0.67f, v); U[r + 3] = new UV2(u0 + 1f, v);
        }
    }

    // A low mist over the ground where the curtains come down: spray from the rain beating on the land and the sea.
    static void Pool(int index, Vector3 at, float radius, float cover, Color tint, Vector3 camPos, int seed)
    {
        int b = index * PerPool;
        float y = Ground.WaterLevel + 0.35f;
        var lit = new Color(Mathf.Min(1.2f, tint.r * 1.1f), Mathf.Min(1.2f, tint.g * 1.1f), Mathf.Min(1.2f, tint.b * 1.1f));
        for (int j = 0; j < PoolN; j++)
            for (int i = 0; i < PoolN; i++)
            {
                float fx = i / (PoolN - 1f) * 2f - 1f, fz = j / (PoolN - 1f) * 2f - 1f;
                var p = new Vector3(at.x + fx * radius, y, at.z + fz * radius);
                float r = Mathf.Sqrt(fx * fx + fz * fz);
                float fall = 1f - Mathf.SmoothStep(0f, 1f, Mathf.Clamp01((r - 0.2f) / 0.8f));
                float dist = (camPos - p).magnitude;
                float near = Mathf.SmoothStep(0f, 1f, Mathf.Clamp01((dist - 6f) / 20f));
                float a = Mathf.Sqrt(Mathf.Clamp01(cover * fall * near));
                int vi = b + j * PoolN + i;
                PV[vi] = p;
                PC[vi] = new Color(lit.r * a, lit.g * a, lit.b * a, a);
                PU[vi] = new UV2((p.x + seed * 13.1f) / 19f, (p.z + seed * 7.7f) / 19f);
            }
    }

    static unsafe void CopyUv(UV2[] from, Il2CppStructArray<UV2> to)
    {
        fixed (UV2* src = from) Buffer.MemoryCopy(src, (void*)(to.Pointer + 4 * IntPtr.Size), from.Length * 8L, from.Length * 8L);
    }

    public static void Clear()
    {
        if (_go != null) Object.Destroy(_go);
        if (_poolGo != null) Object.Destroy(_poolGo);
        if (_mesh != null) Object.Destroy(_mesh);
        if (_poolMesh != null) Object.Destroy(_poolMesh);
        _go = _poolGo = null; _mesh = _poolMesh = null;
        _shown = false;
        Drawn = 0;
    }
}
