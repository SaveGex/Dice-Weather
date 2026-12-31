using System;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;
using UV2 = UnityEngine.Vector2;
using UV3 = UnityEngine.Vector3;

namespace Weather;

// A see-through tube of mist rebuilt each frame from rings (centre, radius, how dense), faceted like the islands'
// paper. The game build has no see-through HDRP shader left, but it keeps the old particle shader for its ripples,
// and HDRP draws that one see-through: it is unlit, so the faces are shaded here from the sun's direction.
internal sealed class Tube
{
    readonly int _sides, _rings;
    readonly UV3[] _v, _n;
    readonly Color[] _c;
    readonly Il2CppStructArray<UV3> _gv, _gn;
    readonly Il2CppStructArray<Color> _gc;
    public readonly Vector3[] Centre;
    public readonly float[] Radius, Alpha;
    readonly float[] _key;
    readonly int[] _order;
    public GameObject Go;
    Mesh _mesh;
    static Material _mat;
    static Shader _shader;
    static bool _tried;

    public static bool Available
    {
        get
        {
            if (!_tried) { _tried = true; _shader = Shader.Find("Legacy Shaders/Particles/Alpha Blended Premultiply"); }
            return _shader != null;
        }
    }

    // The see-through material: colour and cover come from the vertices (see Build).
    internal static Material Mat()
    {
        if (_mat != null) return _mat;
        if (!Available) return null;
        _mat = new Material(_shader) { name = "dice-weather-mist" };
        _mat.hideFlags = HideFlags.HideAndDontSave;
        _mat.SetTexture("_MainTex", Bits.White());
        return _mat;
    }

    public Tube(string name, int sides, int rings)
    {
        _sides = sides; _rings = rings;
        int quads = sides * (rings - 1), nv = quads * 4;
        _v = new UV3[nv]; _n = new UV3[nv]; _c = new Color[nv];
        _gv = new Il2CppStructArray<UV3>(nv); _gn = new Il2CppStructArray<UV3>(nv); _gc = new Il2CppStructArray<Color>(nv);
        Centre = new Vector3[rings]; Radius = new float[rings]; Alpha = new float[rings];
        _key = new float[sides]; _order = new int[sides];
        var mat = Mat();
        if (mat == null) return;
        Go = new GameObject(name);
        Object.DontDestroyOnLoad(Go);
        _mesh = new Mesh { name = name };
        _mesh.MarkDynamic();
        // The shader draws both sides of a face, so one winding is enough.
        var tris = new int[quads * 6];
        for (int q = 0; q < quads; q++)
        {
            int b = q * 4, o = q * 6;
            tris[o] = b; tris[o + 1] = b + 1; tris[o + 2] = b + 2; tris[o + 3] = b; tris[o + 4] = b + 2; tris[o + 5] = b + 3;
        }
        var uv = new Il2CppStructArray<UV2>(nv);
        for (int i = 0; i < nv; i++) uv[i] = new UV2(0.5f, 0.5f);
        _mesh.vertices = _gv; _mesh.normals = _gn; _mesh.colors = _gc; _mesh.uv = uv;
        _mesh.triangles = new Il2CppStructArray<int>(tris);
        _mesh.bounds = new Bounds(UV3.zero, UV3.one * 5000f);
        Go.AddComponent<MeshFilter>().sharedMesh = _mesh;
        var mr = Go.AddComponent<MeshRenderer>();
        mr.sharedMaterial = mat;
        mr.shadowCastingMode = ShadowCastingMode.Off;
        mr.receiveShadows = false;
    }

    // thread(height fraction, around fraction) -> radius factor; spin turns it.
    public void Build(Color colour, float spin, Func<float, float, float> thread, Vector3 s1, Vector3 s2)
    {
        if (Go == null) return;
        Light.Refresh();
        // Nothing here writes depth, so faces are drawn in order: the far side of the tube first, the near side last.
        var cam = View.Cam;
        var mid = Centre[_rings / 2];
        var look = cam != null ? (Vector3)cam.transform.position - mid : Vector3.up;
        for (int s = 0; s < _sides; s++)
        {
            float a = (s + 0.5f) / _sides * Mathf.PI * 2f + spin;
            _key[s] = Vector3.Dot(s1 * Mathf.Cos(a) + s2 * Mathf.Sin(a), look);
            _order[s] = s;
        }
        Array.Sort(_key, _order);
        int k = 0;
        for (int si = 0; si < _sides; si++)
            for (int j = 0; j < _rings - 1; j++)
            {
                int s = _order[si];
                float u0 = s / (float)_sides, u1 = (s + 1) / (float)_sides;
                float f0 = j / (float)(_rings - 1), f1 = (j + 1) / (float)(_rings - 1);
                float a0 = u0 * Mathf.PI * 2f + spin, a1 = u1 * Mathf.PI * 2f + spin;
                float r00 = Radius[j] * thread(f0, u0), r01 = Radius[j] * thread(f0, u1), r10 = Radius[j + 1] * thread(f1, u0), r11 = Radius[j + 1] * thread(f1, u1);
                var p0 = Centre[j] + (s1 * Mathf.Cos(a0) + s2 * Mathf.Sin(a0)) * r00;
                var p1 = Centre[j] + (s1 * Mathf.Cos(a1) + s2 * Mathf.Sin(a1)) * r01;
                var p2 = Centre[j + 1] + (s1 * Mathf.Cos(a1) + s2 * Mathf.Sin(a1)) * r11;
                var p3 = Centre[j + 1] + (s1 * Mathf.Cos(a0) + s2 * Mathf.Sin(a0)) * r10;
                var n = Vector3.Cross(p1 - p0, p3 - p0).normalized;
                if (Vector3.Dot(n, p0 - Centre[j]) < 0f) n = -n;
                var lit = Light.Shade(n) * colour;
                // The inside of the far wall, seen through the near one, is in its own shade.
                if (Vector3.Dot(n, look) < 0f) lit *= 0.72f;
                // Alpha is how much the tube hides of what is behind it, through both walls: o = 1 - sqrt(1 - a) a wall.
                // The shader outputs colour x alpha and blends by alpha x alpha, so the vertex carries sqrt(o) in both.
                float al0 = Mathf.Sqrt(1f - Mathf.Sqrt(1f - Mathf.Clamp01(Alpha[j]))), al1 = Mathf.Sqrt(1f - Mathf.Sqrt(1f - Mathf.Clamp01(Alpha[j + 1])));
                var c0 = new Color(lit.r * al0, lit.g * al0, lit.b * al0, al0);
                var c1 = new Color(lit.r * al1, lit.g * al1, lit.b * al1, al1);
                _v[k] = p0; _v[k + 1] = p1; _v[k + 2] = p2; _v[k + 3] = p3;
                _n[k] = _n[k + 1] = _n[k + 2] = _n[k + 3] = n;
                _c[k] = c0; _c[k + 1] = c0; _c[k + 2] = c1; _c[k + 3] = c1;
                k += 4;
            }
        Copy(_v, _gv); Copy(_n, _gn); Copy(_c, _gc);
        _mesh.vertices = _gv; _mesh.normals = _gn; _mesh.colors = _gc;
        if (!Go.activeSelf) Go.SetActive(true);
    }

    public void Hide() { if (Go != null && Go.activeSelf) Go.SetActive(false); }

    public void Destroy()
    {
        if (Go != null) Object.Destroy(Go);
        if (_mesh != null) Object.Destroy(_mesh);
        Go = null; _mesh = null;
    }

    internal static unsafe void Copy(UV3[] from, Il2CppStructArray<UV3> to)
    {
        fixed (UV3* src = from) Buffer.MemoryCopy(src, (void*)(to.Pointer + 4 * IntPtr.Size), from.Length * 12L, from.Length * 12L);
    }

    internal static unsafe void Copy(Color[] from, Il2CppStructArray<Color> to)
    {
        fixed (Color* src = from) Buffer.MemoryCopy(src, (void*)(to.Pointer + 4 * IntPtr.Size), from.Length * 16L, from.Length * 16L);
    }

    // The light the unlit mist is shaded by: the sun's direction and colour, dimmed at night and under storms. The gloom
    // of storms and the tone of night are laid over the whole picture afterwards, this included, so they are not here.
    internal static class Light
    {
        static UnityEngine.Light _sun;
        static float _next;
        static Vector3 _toSun = new(0.3f, 0.8f, 0.2f);
        static Color _sunColour = Color.white;
        static float _level = 1f;

        public static void Refresh()
        {
            float t = Time.unscaledTime;
            if (t < _next) return;
            _next = t + 0.5f;
            if (_sun == null)
            {
                _sun = RenderSettings.sun;
                if (_sun == null)
                    foreach (var l in Object.FindObjectsOfType<UnityEngine.Light>())
                        if (l != null && l.type == LightType.Directional && l.isActiveAndEnabled) { _sun = l; break; }
            }
            if (_sun != null)
            {
                _toSun = -((Vector3)_sun.transform.forward).normalized;
                var c = _sun.color;
                float m = Mathf.Max(c.r, Mathf.Max(c.g, c.b));
                _sunColour = m > 0.01f ? new Color(c.r / m, c.g / m, c.b / m) : Color.white;
            }
            _level = Mathf.Lerp(1f, 0.35f, Day.NightLevel) * (1f - 0.3f * Sky.StormLevel);
        }

        public static Vector3 ToSun => _toSun;
        public static Color SunColour => _sunColour;

        public static Color Shade(Vector3 n)
        {
            float lambert = Mathf.Max(0f, Vector3.Dot(n, _toSun));
            float sky = 0.34f * (0.7f + 0.3f * n.y);
            var c = new Color(sky, sky, sky) + _sunColour * (lambert * 0.4f);
            return c * _level;
        }
    }
}
