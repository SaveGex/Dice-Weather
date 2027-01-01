using System;
using System.Collections.Generic;
using DiceKingdoms.Interface;
using UnityEngine;
using UnityEngine.Rendering.HighDefinition;
using Object = UnityEngine.Object;

namespace Weather;

// Night. The windows of the houses glow (the game's own glowing palette cells, turned up a little) and throw their light
// out onto the ground: a light at every window in view, shaped like the window with its cross of bars, cast down in
// front of it, so a lit window makes a patch of light on the ground and whatever stands in it casts a shadow (the
// nearest windows have real shadows). The villagers out at night carry a small lantern. A low mist rises in which the
// lights glow. All of it fades in at dusk and out at dawn with the clock of the day.
//
// The windows are found in the building models themselves: the faces painted with the palette cells that glow, grouped
// into windows, once per model.
internal static class Night
{
    public static float Level { get; private set; }
    public static float MistAmount => Plugin.NightMist.Value && Plugin.DayNight.Value ? Level * 0.3f : 0f;
    public static bool WantsMist => MistAmount > 0.03f;
    public static float Lumens = 70f;              // a window of one square unit (test command lamps N)

    // ---- the glow of the windows themselves ----
    static readonly List<(Material M, float Factor)> Glows = new();
    static readonly HashSet<int> Seen = new();
    static float _appliedGlow = -1f;
    static readonly int EmissionFactor = Shader.PropertyToID("_EmissionFactor");
    static readonly int EmissionPalette = Shader.PropertyToID("_EmissionPalette");
    static readonly int EmissionTint = Shader.PropertyToID("_EmissionTint");

    // ---- windows ----
    struct Win { public Vector3 Pos, Normal; public float Size, Open; public bool Lamp; }
    // R: the building part whose windows these are; its own glow (the game dims it on a sick, hungry or burnt
    // building, and hides it on a ruined one) is what the light follows.
    // Pool: the middle of the patch of light it throws on the ground; Reach: its light's range; Power: how strong it is
    // (the lamp's size, as Aim works it out).
    // Bright: how bright its patch is (the light falls off with the distance down to it: a window up high lights the
    // ground faintly, and mostly where its own building hides it).
    struct Spot { public Vector3 Pos, Normal, Pool; public float Size, Open, Base, Reach, Power, Bright; public long Key; public bool Lamp; public Renderer R; }
    static readonly Dictionary<int, Win[]> ByMesh = new();          // per model (mesh id, emission palette id)
    static readonly Dictionary<int, bool[]> Glowing = new();        // per emission palette: which of the 64 cells glow
    static readonly List<Spot> Spots = new();
    static readonly HashSet<string> Unreadable = new();
    static float _nextScan, _nextPick;
    static int _scanned;

    sealed class Lamp
    {
        public GameObject Go;
        public Light L;
        public HDAdditionalLightData Hd;
        public long Key = NoKey;
        public float Fade, Size, Phase, Glow = 1f;
        public bool Want, Shadow, Point;
    }
    // As many window lights as are worth having on the screen at once (HDRP's limit on lights on screen is far above
    // it); which ones is decided by what they light on the screen, not by their distance from the camera.
    public static int Budget = 160;
    const int MaxShadows = 8;
    // Window keys come from instance ids, which are negative for anything made while the game runs (every building put
    // down): "no window" has to be a value no key can take, not any negative one.
    const long NoKey = long.MinValue;
    static readonly List<Lamp> Lamps = new();
    static Texture2D _cookie;

    // ---- lanterns ----
    sealed class Lantern
    {
        public InhabitantVisual Iv;
        public Transform Model, Hand;
        public GameObject Go;
        public Light L;
        public HDAdditionalLightData Hd;
        public float Phase, Fade;
        public bool Lit;
    }
    const int MaxLanterns = 40;
    static readonly Dictionary<IntPtr, Lantern> Lanterns = new();
    static readonly List<IntPtr> Gone = new();
    static float _nextLanterns;
    static Mesh _lanternMesh;
    static Material _lanternMat;

    public static void Frame(float dt, float t)
    {
        Level = Mathf.MoveTowards(Level, Plugin.NightLights.Value || Plugin.NightMist.Value ? Day.NightLevel : 0f, dt * 0.5f);
        bool lights = Plugin.NightLights.Value && Level > 0.02f;
        if (!lights) { if (_appliedGlow > 0f || Lamps.Count > 0 || Lanterns.Count > 0) Restore(); return; }
        if (t > _nextScan) { _nextScan = t + 4f; Plugin.Try("night scan", Scan); }
        if (Mathf.Abs(Level - _appliedGlow) > 0.01f)
        {
            _appliedGlow = Level;
            foreach (var (m, f) in Glows) if (m != null) m.SetFloat(EmissionFactor, f * (1f + 0.6f * Level));
        }
        if (t > _nextPick) { _nextPick = t + 0.35f; Plugin.Try("window lights", Pick); }
        foreach (var lamp in Lamps)
        {
            lamp.Fade = Mathf.MoveTowards(lamp.Fade, lamp.Want ? 1f : 0f, dt * 2.5f);
            bool on = lamp.Fade > 0.001f;
            if (lamp.Go.activeSelf != on) lamp.Go.SetActive(on);
            if (!on) continue;
            // A torch flickers; a window's light is steady.
            float flicker = lamp.Point ? 0.8f + 0.2f * Mathf.Sin(t * 8.3f + lamp.Phase) * Mathf.Sin(t * 5.1f + lamp.Phase * 2f) : 1f;
            lamp.Hd.intensity = Lumens * Level * lamp.Size * lamp.Glow * flicker * lamp.Fade;
        }
        if (t > _nextLanterns) { _nextLanterns = t + 1f; Plugin.Try("lanterns", Lanterns_); }
        foreach (var l in Lanterns.Values)
        {
            if (l.Hd == null || l.L == null) continue;
            l.Fade = Mathf.MoveTowards(l.Fade, l.Lit ? 1f : 0f, dt * 3f);
            bool on = l.Fade > 0.001f;
            if (l.L.enabled != on) l.L.enabled = on;
            if (!on) continue;
            float flicker = 0.8f + 0.2f * Mathf.Sin(t * 9.1f + l.Phase) * Mathf.Sin(t * 5.3f + l.Phase * 3f);
            l.Hd.intensity = 9f * Level * flicker * l.Fade;
        }
    }

    // ---- finding the windows ----

    static void Scan()
    {
        Spots.Clear();
        foreach (var g in Ground.All)
        {
            var b = g.transform.Find("Buildings");
            if (b == null) continue;
            foreach (var r in b.GetComponentsInChildren<MeshRenderer>(false))
            {
                if (r == null || !r.enabled) continue;
                string name = r.name;
                // Only the nearest level of detail: the others are the same windows again.
                if (name.EndsWith("_LOD1", StringComparison.Ordinal) || name.EndsWith("_LOD2", StringComparison.Ordinal) || name.EndsWith("_LOD3", StringComparison.Ordinal)) continue;
                var m = r.sharedMaterial;
                if (m == null || !m.HasProperty(EmissionFactor)) continue;
                float factor = m.GetFloat(EmissionFactor);
                if (Seen.Add(m.GetInstanceID()) && factor > 0.001f) Glows.Add((m, factor));
                if (factor <= 0.001f) continue;
                var mf = r.GetComponent<MeshFilter>();
                var mesh = mf != null ? mf.sharedMesh : null;
                if (mesh == null) continue;
                var wins = WindowsOf(mesh, r);
                if (wins.Length == 0) continue;
                var tr = r.transform;
                float scale = Mathf.Abs(tr.lossyScale.x);
                long id = r.GetInstanceID();
                // A building put down mirrored has a negative scale: a normal goes through the inverse transpose, or
                // its light would face back into the house.
                var toWorldN = tr.worldToLocalMatrix.transpose;
                float baseGlow = BaseGlow(r);
                for (int i = 0; i < wins.Length; i++)
                {
                    var w = wins[i];
                    Vector3 n = toWorldN.MultiplyVector(w.Normal);
                    Spots.Add(Place(new Spot { Pos = tr.TransformPoint(w.Pos), Normal = n.normalized, Size = w.Size * scale, Open = w.Open, Base = baseGlow, Key = id * 64 + i, Lamp = w.Lamp, R = r }));
                }
            }
        }
        _appliedGlow = -1f;
        if (Spots.Count != _scanned) { _scanned = Spots.Count; Plugin.L.LogInfo($"Night: {Spots.Count} lit windows on the islands ({ByMesh.Count} building models looked at{(Unreadable.Count > 0 ? $", {Unreadable.Count} unknown" : "")})."); }
    }

    // Where a window's light lands: its light looks out and some 40 degrees down, so the patch on the ground lies about
    // 1.2 times the window's height out in front of it (a lamp's light is all round it).
    static Spot Place(Spot s)
    {
        if (s.Lamp)
        {
            s.Power = Mathf.Clamp(s.Size * 3f + 0.2f, 0.25f, 0.9f);
            float gy = Ground.Height(s.Pos, out float y0, out _) ? y0 : s.Pos.y - 1f;
            s.Pool = new Vector3(s.Pos.x, gy, s.Pos.z);
            s.Reach = Shorter(Mathf.Clamp(1.2f + s.Size * 6f, 1.2f, 3f), s.Pos.y - gy);
            s.Bright = s.Power / Mathf.Max(0.36f, (s.Pos.y - gy) * (s.Pos.y - gy));
            return s;
        }
        var flat = new Vector3(s.Normal.x, 0f, s.Normal.z);
        flat = flat.sqrMagnitude > 1e-4f ? flat.normalized : Vector3.forward;
        float ground = Ground.Height(s.Pos + flat * 0.8f, out float y, out _) ? y : s.Pos.y - 1f;
        float h = Mathf.Clamp(s.Pos.y - ground, 0.1f, 3f);
        s.Pool = new Vector3(s.Pos.x + flat.x * h * 1.2f, ground, s.Pos.z + flat.z * h * 1.2f);
        s.Reach = Shorter(Mathf.Clamp(1.4f + s.Size * 6f, 1.6f, 4.5f), h * 1.56f);
        s.Power = Mathf.Clamp(s.Size * s.Size * 6f + 0.25f, 0.3f, 1.6f) * (0.35f + 0.65f * s.Open);
        float d = h * 1.56f;
        s.Bright = s.Power / Mathf.Max(0.36f, d * d);
        return s;
    }

    // A light's range cut down by Reach, but never so short that it no longer reaches the middle of its patch on the
    // ground (a window up high keeps the range it had).
    static float Shorter(float full, float toPool) => Mathf.Min(full, Mathf.Max(full * Reach, toPool * 1.3f));

    // The windows of one model: faces painted with glowing cells, standing upright, grouped by nearness.
    static Win[] WindowsOf(Mesh mesh, MeshRenderer r)
    {
        var mats = r.sharedMaterials;
        var tex0 = mats.Length > 0 && mats[0] != null ? mats[0].GetTexture(EmissionPalette) : null;
        int key = mesh.GetInstanceID() * 397 ^ (tex0 != null ? tex0.GetInstanceID() : 0);
        if (ByMesh.TryGetValue(key, out var have)) return have;
        var found = Array.Empty<Win>();
        // The game's models are not readable while it runs: their windows come from the table made from them
        // (WindowTable). A readable model that is not in it (a mod's) is looked at here.
        if (Table().TryGetValue(mesh.name, out var known)) found = known;
        else if (mesh.isReadable)
        {
            try { found = Find(mesh, mats, Mathf.Abs(r.transform.lossyScale.x)); }
            catch (Exception e) { if (Unreadable.Add(mesh.name)) Plugin.L.LogWarning($"Night: windows of '{mesh.name}': {e.Message}"); }
        }
        else Unreadable.Add(mesh.name);
        ByMesh[key] = found;
        return found;
    }

    static Dictionary<string, Win[]> _table;

    static Dictionary<string, Win[]> Table()
    {
        if (_table != null) return _table;
        _table = new Dictionary<string, Win[]>();
        foreach (var line in WindowTable.Data.Split('\n'))
        {
            int eq = line.IndexOf('=');
            if (eq <= 0) continue;
            var list = new List<Win>();
            foreach (var item in line.Substring(eq + 1).Split(';'))
            {
                var f = item.Substring(1).Split(',');
                if (f.Length < 7) continue;
                float F(int i) => float.Parse(f[i], System.Globalization.CultureInfo.InvariantCulture);
                list.Add(new Win { Lamp = item[0] == 'l', Pos = new Vector3(F(0), F(1), F(2)), Normal = new Vector3(F(3), F(4), F(5)), Size = F(6), Open = f.Length > 7 ? F(7) : 1f });
            }
            _table[line.Substring(0, eq).Trim()] = list.ToArray();
        }
        return _table;
    }

    static Win[] Find(Mesh mesh, Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppReferenceArray<Material> mats, float scale)
    {
        var gv = mesh.vertices; var gu = mesh.uv;
        if (gu.Length != gv.Length) return Array.Empty<Win>();
        var verts = new Vector3[gv.Length]; var uvs = new Vector2[gu.Length];
        for (int i = 0; i < gv.Length; i++) { verts[i] = gv[i]; uvs[i] = gu[i]; }
        var subs = new List<int[]>();
        for (int k = 0; k < mesh.subMeshCount; k++) { var t = mesh.GetTriangles(k); var x = new int[t.Length]; for (int i = 0; i < x.Length; i++) x[i] = t[i]; subs.Add(x); }
        return Find(verts, uvs, subs, mats, scale);
    }

    static Win[] Find(Vector3[] verts, Vector2[] uvs, List<int[]> subs, Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppReferenceArray<Material> mats, float scale)
    {
        var cs = new List<Vector3>();     // emissive faces: centre, normal, area
        var ns = new List<Vector3>();
        var areas = new List<float>();
        for (int sub = 0; sub < subs.Count; sub++)
        {
            var mat = mats.Length > 0 ? mats[Math.Min(sub, mats.Length - 1)] : null;
            var glow = GlowingCells(mat);
            if (glow == null) continue;
            var tris = subs[sub];
            for (int i = 0; i + 2 < tris.Length && cs.Count < 4000; i += 3)
            {
                int ia = tris[i], ib = tris[i + 1], ic = tris[i + 2];
                Vector2 ua = uvs[ia], ub = uvs[ib], uc = uvs[ic];
                float u = (ua.x + ub.x + uc.x) / 3f, v = (ua.y + ub.y + uc.y) / 3f;
                int cx = Math.Clamp((int)(u * 8f), 0, 7), cy = Math.Clamp((int)(v * 8f), 0, 7);
                if (!glow[cy * 8 + cx]) continue;
                Vector3 a = verts[ia], b = verts[ib], c = verts[ic];
                var cross = Vector3.Cross(b - a, c - a);
                float area = cross.magnitude * 0.5f;
                if (area < 1e-6f) continue;
                cs.Add((a + b + c) / 3f);
                ns.Add(cross / (area * 2f));
                areas.Add(area);
            }
        }
        if (cs.Count == 0) return Array.Empty<Win>();
        // Group the faces: near each other (in world units) and facing the same way.
        int n = cs.Count;
        var parent = new int[n];
        for (int i = 0; i < n; i++) parent[i] = i;
        int Root(int i) { while (parent[i] != i) { parent[i] = parent[parent[i]]; i = parent[i]; } return i; }
        float near = 0.2f / Mathf.Max(scale, 1e-4f);
        float near2 = near * near;
        for (int i = 0; i < n; i++)
            for (int j = i + 1; j < n; j++)
                if ((cs[i] - cs[j]).sqrMagnitude < near2 && Vector3.Dot(ns[i], ns[j]) > 0.8f)
                {
                    int ri = Root(i), rj = Root(j);
                    if (ri != rj) parent[ri] = rj;
                }
        var sums = new Dictionary<int, (Vector3 P, Vector3 N, float A)>();
        for (int i = 0; i < n; i++)
        {
            int k = Root(i);
            sums.TryGetValue(k, out var s);
            sums[k] = (s.P + cs[i] * areas[i], s.N + ns[i] * areas[i], s.A + areas[i]);
        }
        var wins = new List<Win>();
        foreach (var s in sums.Values)
        {
            var normal = s.N / s.A;
            if (normal.magnitude < 0.5f) continue;      // faces pointing every way: not a window
            normal = normal.normalized;
            // Upright faces only: a window or a door, not glowing bits on a roof or a field of wheat.
            if (Mathf.Abs(normal.y) > 0.6f) continue;
            float size = Mathf.Sqrt(s.A) * scale;
            if (size < 0.03f) continue;
            wins.Add(new Win { Pos = s.P / s.A, Normal = normal, Size = Mathf.Sqrt(s.A) });
            if (wins.Count >= 63) break;
        }
        return wins.ToArray();
    }

    // Which palette cells glow in a material (its emission palette, read back once).
    static bool[] GlowingCells(Material m)
    {
        if (m == null || !m.HasProperty(EmissionPalette) || !m.HasProperty(EmissionFactor) || m.GetFloat(EmissionFactor) <= 0.001f) return null;
        var tex = m.GetTexture(EmissionPalette);
        if (tex == null) return null;
        int id = tex.GetInstanceID();
        if (Glowing.TryGetValue(id, out var have)) return have;
        int w = tex.width, h = tex.height;
        var rt = RenderTexture.GetTemporary(w, h, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
        var before = RenderTexture.active;
        Graphics.Blit(tex, rt);
        RenderTexture.active = rt;
        var copy = new Texture2D(w, h, TextureFormat.RGBA32, false, false);
        copy.ReadPixels(new Rect(0, 0, w, h), 0, 0);
        copy.Apply(false);
        RenderTexture.active = before;
        RenderTexture.ReleaseTemporary(rt);
        var cells = new bool[64];
        int lit = 0;
        for (int cy = 0; cy < 8; cy++)
            for (int cx = 0; cx < 8; cx++)
            {
                var c = copy.GetPixelBilinear((cx + 0.5f) / 8f, (cy + 0.5f) / 8f);
                if (Mathf.Max(c.r, Mathf.Max(c.g, c.b)) > 0.1f) { cells[cy * 8 + cx] = true; lit++; }
            }
        Object.Destroy(copy);
        Glowing[id] = cells;
        Plugin.L.LogInfo($"Night: emission palette '{tex.name}' ({w}x{h}) has {lit} glowing cells.");
        return cells;
    }

    // ---- lights at the windows in view ----

    static float Brightest(Color c) => Mathf.Max(c.r, Mathf.Max(c.g, c.b));

    // The game's paper shader blends the emission toward _EmissionTint by its alpha: a healthy house has (0,0,0,0),
    // its glow as painted; a sick one (0,0,0,1), its windows dark.
    static float Tinted(Color c) => Mathf.Lerp(1f, Brightest(c), Mathf.Clamp01(c.a));

    // How bright the part's windows are as the game made them: the tint of its own base material.
    static float BaseGlow(Renderer r)
    {
        try
        {
            var cpo = r.GetComponent<ColoredPaperOverrides>();
            var bases = cpo != null ? cpo.baseMaterials : null;
            if (bases != null && bases.Length > 0 && bases[0] != null && bases[0].HasProperty(EmissionTint)) return Mathf.Max(0.05f, Tinted(bases[0].GetColor(EmissionTint)));
        }
        catch (Exception) { }
        return 1f;
    }

    // How bright the windows are now against that: 0 for a ruin, dim for a sick or burnt house.
    static float GlowNow(in Spot s)
    {
        var r = s.R;
        if (r == null || !r.enabled || !r.gameObject.activeInHierarchy) return 0f;
        var m = r.sharedMaterial;
        if (m == null || !m.HasProperty(EmissionTint)) return 1f;
        return Mathf.Clamp(Tinted(m.GetColor(EmissionTint)) / s.Base, 0f, 1.2f);
    }

    static readonly List<(float D, int I)> Order = new();
    static readonly List<(float D, long Key)> ByDistance = new();
    static readonly Dictionary<long, float> GlowOf = new();
    static readonly HashSet<long> LitNow = new();
    static readonly Dictionary<long, int> Chosen = new();
    static int _inView, _dim;
    // How far the lights reach against the first sizes (the patch a window lights lies well inside its reach, and looks
    // the same): the game lights everything through HDRP's clusters (32-pixel tiles cut into depth slices), and takes at
    // most 8 lights in a cell, the rest silently left out; shorter lights share cells with fewer others.
    public static float Reach = 0.7f;

    // How far a point on the screen (viewport units) is from its middle: 0 there, 1 at an edge, more outside.
    static float Edge(Vector3 vp) => 2f * Mathf.Max(Mathf.Abs(vp.x - 0.5f), Mathf.Abs(vp.y - 0.5f));

    static void Pick()
    {
        var cam = View.Cam;
        if (cam == null) return;
        Vector3 camPos = cam.transform.position;
        // Viewport units per world unit at one unit's distance (the screen's height).
        float perUnit = 1f / (2f * MathF.Tan(cam.fieldOfView * 0.5f * Mathf.Deg2Rad));
        float aspect = Mathf.Max(0.1f, cam.aspect);
        Order.Clear();
        GlowOf.Clear();
        LitNow.Clear();
        foreach (var lamp in Lamps) if (lamp.Want && lamp.Key != NoKey) LitNow.Add(lamp.Key);
        _inView = _dim = 0;
        Shines.Clear();
        for (int i = 0; i < Spots.Count; i++)
        {
            var s = Spots[i];
            // On the screen if the patch of light it throws is (all of it, out to the light's reach), or the window is.
            Vector3 vw = cam.WorldToViewportPoint(s.Pos), vp = cam.WorldToViewportPoint(s.Pool);
            if (vw.z <= 0f && vp.z <= 0f) continue;
            float r = vp.z > 0.05f ? s.Reach * perUnit / vp.z : 1f;
            bool poolSeen = vp.z > 0f && vp.x > -r / aspect && vp.x < 1f + r / aspect && vp.y > -r && vp.y < 1f + r;
            bool winSeen = vw.z > 0f && vw.x > -0.03f && vw.x < 1.03f && vw.y > -0.03f && vw.y < 1.03f;
            if (!poolSeen && !winSeen) continue;
            _inView++;
            float glow = GlowNow(s);
            if (glow < 0.06f) { _dim++; continue; }
            GlowOf[s.Key] = glow;
            Shines.Add(new Shine { Pos = s.Pos, Normal = s.Normal, Size = s.Size, Glow = Mathf.Min(glow, 1.2f), Lamp = s.Lamp });
            // Worth more: a bigger and brighter patch on the screen, nearer its middle. Toward the edges it counts for
            // less, so when there are more windows than lights it is the ones at the edges that go out (fading), and a
            // light that is on keeps its place against one about as good (no flicker between them).
            float centre = Mathf.Min(Edge(vp.z > 0f ? vp : vw), winSeen ? Edge(vw) : 9f);
            float edge = 1f - Mathf.SmoothStep(0f, 1f, (centre - 0.55f) / (0.5f + r * 2f));
            float worth = (0.05f + Mathf.Min(r, 0.5f)) * s.Bright * Mathf.Min(glow, 1f) * (0.12f + 0.88f * edge);
            if (LitNow.Contains(s.Key)) worth *= 1.4f;
            Order.Add((-worth, i));
        }
        Order.Sort((x, y) => x.D.CompareTo(y.D));
        Chosen.Clear();
        int budget = Mathf.Max(0, Budget);
        for (int k = 0; k < Order.Count && k < budget; k++) Chosen[Spots[Order[k].I].Key] = k;
        // Lights already on a chosen window stay there; the rest go out (fading) and are given to new windows.
        foreach (var lamp in Lamps)
        {
            lamp.Want = lamp.Key != NoKey && Chosen.ContainsKey(lamp.Key);
            if (lamp.Want && GlowOf.TryGetValue(lamp.Key, out var g)) lamp.Glow = g;
        }
        foreach (var lamp in Lamps) if (lamp.Want) Chosen.Remove(lamp.Key);
        foreach (var pair in Chosen)
        {
            var s = Spots[Order[pair.Value].I];
            Lamp free = null;
            foreach (var lamp in Lamps) if (!lamp.Want && lamp.Fade <= 0.001f && lamp.Point == s.Lamp) { free = lamp; break; }
            if (free == null)
            {
                if (Lamps.Count >= budget + 24) continue;
                free = Make(s.Lamp);
                Lamps.Add(free);
            }
            Aim(free, s);
            free.Key = s.Key;
            free.Want = true;
            free.Fade = 0f;
            free.Glow = GlowOf.TryGetValue(s.Key, out var g0) ? g0 : 1f;
        }
        // Real shadows for the nearest few lit windows only.
        ByDistance.Clear();
        foreach (var lamp in Lamps) if (lamp.Want && !lamp.Point) ByDistance.Add((((Vector3)lamp.Go.transform.position - camPos).sqrMagnitude, lamp.Key));
        ByDistance.Sort((x, y) => x.D.CompareTo(y.D));
        Nearest.Clear();
        for (int k = 0; k < ByDistance.Count && Nearest.Count < MaxShadows; k++) Nearest.Add(ByDistance[k].Key);
        foreach (var lamp in Lamps) SetShadow(lamp, lamp.Want && Nearest.Contains(lamp.Key));
    }

    static readonly HashSet<long> Nearest = new();

    // The windows and lamps glowing in view (whether or not a light of their own is on), for the puddles to mirror:
    // filled each time the lights are picked.
    public struct Shine { public Vector3 Pos, Normal; public float Size, Glow; public bool Lamp; }
    public static readonly List<Shine> Shines = new();

    // The lanterns alight now: where, and how much (for the puddles to mirror).
    public static void LanternsLit(List<(Vector3 At, float Power)> into)
    {
        foreach (var l in Lanterns.Values)
        {
            if (l.Fade <= 0.02f || l.Go == null || l.L == null) continue;
            into.Add((l.L.transform.position, l.Fade));
        }
    }

    // A window's light (a spot through the window's frame) or a lamp's (a torch, a lantern on a post: a point).
    static Lamp Make(bool point)
    {
        var go = new GameObject(point ? "dice-weather-lamp-light" : "dice-weather-window-light");
        Object.DontDestroyOnLoad(go);
        go.SetActive(false);
        var hd = go.AddHDLight(point ? HDLightTypeAndShape.Point : HDLightTypeAndShape.PyramidSpot);
        var l = go.GetComponent<Light>();
        hd.color = point ? new Color(1f, 0.6f, 0.3f) : new Color(1f, 0.66f, 0.36f);
        hd.intensity = 0f;
        hd.volumetricDimmer = 2f;
        l.shadows = LightShadows.None;
        if (point) return new Lamp { Go = go, L = l, Hd = hd, Point = true, Phase = UnityEngine.Random.value * 10f };
        hd.SetSpotAngle(100f);
        hd.aspectRatio = 1f;
        hd.volumetricDimmer = 2f;
        hd.shadowNearPlane = 0.02f;
        hd.SetCookie(Cookie());
        l.shadows = LightShadows.None;
        return new Lamp { Go = go, L = l, Hd = hd, Phase = UnityEngine.Random.value * 10f };
    }

    // In front of the window, looking out and down at the ground before it.
    static void Aim(Lamp lamp, Spot s)
    {
        if (lamp.Point)
        {
            lamp.Go.transform.position = s.Pos;
            lamp.Size = s.Power;
            lamp.Hd.range = s.Reach;
            return;
        }
        var flat = new Vector3(s.Normal.x, 0f, s.Normal.z);
        flat = flat.sqrMagnitude > 1e-4f ? flat.normalized : Vector3.forward;
        var dir = (flat * 0.77f + Vector3.down * 0.64f).normalized;        // about 40 degrees down
        lamp.Go.transform.position = s.Pos + flat * 0.04f;
        lamp.Go.transform.rotation = UnityEngine.Quaternion.LookRotation(dir, Vector3.up);
        // A window partly shut in by its own building (the table knows how much) sends less light out.
        lamp.Size = s.Power;
        lamp.Hd.range = s.Reach;
        lamp.Hd.aspectRatio = 1f;
    }

    static void SetShadow(Lamp lamp, bool on)
    {
        if (lamp.Shadow == on) return;
        lamp.Shadow = on;
        lamp.L.shadows = on ? LightShadows.Soft : LightShadows.None;
        if (on)
        {
            lamp.Hd.SetShadowResolutionOverride(true);
            lamp.Hd.SetShadowResolution(256);
        }
    }

    // The window's light: four panes with a cross of bars and a frame, soft at the edges.
    static Texture2D Cookie()
    {
        if (_cookie != null) return _cookie;
        const int N = 64;
        _cookie = new Texture2D(N, N, TextureFormat.RGBA32, false, true) { name = "dice-weather-window-cookie", wrapMode = TextureWrapMode.Clamp };
        _cookie.hideFlags = HideFlags.HideAndDontSave;
        static float Smooth(float a, float b, float x) { float t = Mathf.Clamp01((x - a) / (b - a)); return t * t * (3f - 2f * t); }
        for (int y = 0; y < N; y++)
            for (int x = 0; x < N; x++)
            {
                float u = (x + 0.5f) / N, v = (y + 0.5f) / N;
                float edge = Mathf.Min(Mathf.Min(u, 1f - u), Mathf.Min(v, 1f - v));
                float frame = Smooth(0.06f, 0.14f, edge);
                float bars = Smooth(0.025f, 0.05f, Mathf.Abs(u - 0.5f)) * Smooth(0.025f, 0.05f, Mathf.Abs(v - 0.5f));
                float k = frame * (0.12f + 0.88f * bars);
                _cookie.SetPixel(x, y, new Color(k, k, k, k));
            }
        _cookie.Apply(false);
        return _cookie;
    }

    // ---- lanterns ----

    static void Lanterns_()
    {
        bool want = Level > 0.25f;
        Gone.Clear();
        foreach (var pair in Lanterns) if (pair.Value.Iv == null) Gone.Add(pair.Key);
        foreach (var k in Gone) { Drop(Lanterns[k]); Lanterns.Remove(k); }
        if (!want) { foreach (var l in Lanterns.Values) Show(l, false, false); return; }
        var cam = View.Cam;
        if (cam == null) return;
        Vector3 camPos = cam.transform.position;
        var near = new List<(float D, Lantern L)>();
        foreach (var iv in Object.FindObjectsOfType<InhabitantVisual>())
        {
            if (iv == null) continue;
            if (!Lanterns.TryGetValue(iv.Pointer, out var l)) Lanterns[iv.Pointer] = l = new Lantern { Iv = iv, Phase = UnityEngine.Random.value * 10f };
            var model = iv.animator != null && iv.animator.isActiveAndEnabled ? iv.animator.transform : null;
            if (model == null || !iv.gameObject.activeInHierarchy) { Show(l, false, false); continue; }
            if (l.Model != model) { l.Model = model; l.Hand = Hand(model); Attach(l); }
            Vector3 p = iv.transform.position;
            Vector3 vp = cam.WorldToViewportPoint(p);
            bool seen = vp.z > 0f && vp.x > -0.15f && vp.x < 1.15f && vp.y > -0.15f && vp.y < 1.15f;
            if (!seen) { Show(l, false, false); continue; }
            // The ones nearest the middle of the screen (and nearer the camera) light up; one already lit keeps its
            // light against one about as near, so they do not swap back and forth.
            float worth = Edge(vp) + 0.004f * vp.z;
            if (l.Lit) worth -= 0.15f;
            near.Add((worth, l));
        }
        near.Sort((a, b) => a.D.CompareTo(b.D));
        for (int i = 0; i < near.Count; i++) Show(near[i].L, true, i < MaxLanterns);
    }

    static Transform Hand(Transform model)
    {
        foreach (var t in model.GetComponentsInChildren<Transform>(true)) if (t.name == "DEF-hand.L") return t;
        return null;
    }

    static void Attach(Lantern l)
    {
        if (l.Go == null)
        {
            l.Go = new GameObject("dice-weather-lantern");
            var body = new GameObject("glow");
            body.transform.SetParent(l.Go.transform, false);
            body.AddComponent<MeshFilter>().sharedMesh = LanternMesh();
            var mr = body.AddComponent<MeshRenderer>();
            mr.sharedMaterial = LanternMaterial();
            mr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            var lightGo = new GameObject("light");
            lightGo.transform.SetParent(l.Go.transform, false);
            lightGo.transform.localPosition = new Vector3(0f, 0.02f, 0f);
            l.Hd = lightGo.AddHDLight(HDLightTypeAndShape.Point);
            l.L = lightGo.GetComponent<Light>();
            l.Hd.color = new Color(1f, 0.62f, 0.3f);
            l.Hd.range = 1.4f;
            l.Hd.intensity = 0f;
            l.Hd.volumetricDimmer = 2f;
            l.L.shadows = LightShadows.None;
        }
        var parent = l.Hand != null ? l.Hand : l.Model;
        l.Go.transform.SetParent(parent, false);
        float s = Mathf.Abs(parent.lossyScale.x);
        l.Go.transform.localScale = Vector3.one * (1f / Mathf.Max(s, 1e-4f));
        // Hanging just below the hand (or at the hip, without one).
        Vector3 at = parent.position;
        l.Go.transform.position = at + (l.Hand != null ? Vector3.down * 0.035f : Vector3.up * 0.12f);
        l.Go.transform.rotation = UnityEngine.Quaternion.identity;
    }

    static void Show(Lantern l, bool body, bool light)
    {
        if (l.Go == null) return;
        if (l.Go.activeSelf != body) l.Go.SetActive(body);
        // The light itself fades in and out (in Frame).
        l.Lit = body && light;
        if (!body) l.Fade = 0f;
    }

    static void Drop(Lantern l) { if (l.Go != null) Object.Destroy(l.Go); l.Go = null; }

    // A small lantern: a glowing box with a dark cap, in the game's flat low-poly look.
    static Mesh LanternMesh()
    {
        if (_lanternMesh != null) return _lanternMesh;
        const float w = 0.016f, h = 0.022f;
        var corners = new[]
        {
            new Vector3(-w, -h, -w), new Vector3(w, -h, -w), new Vector3(w, h, -w), new Vector3(-w, h, -w),
            new Vector3(-w, -h, w), new Vector3(w, -h, w), new Vector3(w, h, w), new Vector3(-w, h, w),
        };
        int[] quads = { 0, 3, 2, 1, 4, 5, 6, 7, 0, 4, 7, 3, 1, 2, 6, 5, 3, 7, 6, 2, 0, 1, 5, 4 };
        var v = new Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppStructArray<UnityEngine.Vector3>(24);
        var tri = new Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppStructArray<int>(36);
        for (int f = 0; f < 6; f++)
        {
            for (int k = 0; k < 4; k++) v[f * 4 + k] = corners[quads[f * 4 + k]];
            int b = f * 4, ti = f * 6;
            tri[ti] = b; tri[ti + 1] = b + 1; tri[ti + 2] = b + 2; tri[ti + 3] = b; tri[ti + 4] = b + 2; tri[ti + 5] = b + 3;
        }
        _lanternMesh = new Mesh { name = "dice-weather-lantern" };
        _lanternMesh.hideFlags = HideFlags.HideAndDontSave;
        _lanternMesh.vertices = v;
        _lanternMesh.triangles = tri;
        _lanternMesh.RecalculateNormals();
        _lanternMesh.RecalculateBounds();
        return _lanternMesh;
    }

    static Material LanternMaterial()
    {
        if (_lanternMat != null) return _lanternMat;
        var shader = Shader.Find("HDRP/Unlit");
        _lanternMat = new Material(shader) { name = "dice-weather-lantern" };
        _lanternMat.hideFlags = HideFlags.HideAndDontSave;
        _lanternMat.SetColor("_UnlitColor", new Color(1f, 0.72f, 0.36f, 1f));
        return _lanternMat;
    }

    // ---- test ----

    // Test: the game's own tint (sick, hungry, burnt, dead) on the building nearest the view, and what its windows show.
    public static string TestTint(string kind)
    {
        DiceKingdoms.Game.BuildingVisual best = null;
        float bd = float.MaxValue;
        foreach (var bv in Object.FindObjectsOfType<DiceKingdoms.Game.BuildingVisual>())
        {
            if (bv == null || !bv.gameObject.activeInHierarchy) continue;
            Vector3 d = (Vector3)bv.transform.position - View.Focus; d.y = 0f;
            if (d.sqrMagnitude < bd) { bd = d.sqrMagnitude; best = bv; }
        }
        if (best == null) return "no building";
        if (kind == "far")
        {
            // the second nearest instead, untouched
            float b2 = float.MaxValue; DiceKingdoms.Game.BuildingVisual second = null;
            foreach (var bv in Object.FindObjectsOfType<DiceKingdoms.Game.BuildingVisual>())
            {
                if (bv == null || bv == best || !bv.gameObject.activeInHierarchy) continue;
                Vector3 d = (Vector3)bv.transform.position - View.Focus; d.y = 0f;
                if (d.sqrMagnitude < b2) { b2 = d.sqrMagnitude; second = bv; }
            }
            if (second != null) best = second;
        }
        var tints = best.buildingTints;
        if (tints != null && best.coloredPaper != null)
        {
            if (kind == "sick") best.coloredPaper.Tint(tints.sickTint);
            else if (kind == "hungry") best.coloredPaper.Tint(tints.hungryTint);
            else if (kind == "burnt") best.coloredPaper.Tint(tints.burntTint);
            else if (kind == "dead") best.coloredPaper.Tint(tints.deathInCombatTint);
        }
        var sb = new System.Text.StringBuilder($"tint {kind} on {best.name}:");
        foreach (var r in best.GetComponentsInChildren<MeshRenderer>(true))
        {
            var m = r.sharedMaterial;
            if (m == null || !m.HasProperty(EmissionTint)) continue;
            string block = "";
            if (r.HasPropertyBlock()) { var mpb = new MaterialPropertyBlock(); r.GetPropertyBlock(mpb); block = $" block {mpb.GetColor(EmissionTint)} f {mpb.GetFloat(EmissionFactor)}"; }
            sb.Append($" [{r.name} {(r.gameObject.activeInHierarchy ? "on" : "off")} mat {m.name} tint {m.GetColor(EmissionTint)} f {m.GetFloat(EmissionFactor):0.00}{block} base {BaseGlow(r):0.00}]");
        }
        return sb.ToString();
    }

    // Test: find the windows again now (after a change to how far their lights reach); the lights are aimed anew.
    public static void Rescan()
    {
        Scan();
        foreach (var l in Lamps) { l.Want = false; l.Key = NoKey; l.Fade = 0f; if (l.Go.activeSelf) l.Go.SetActive(false); }
        Pick();
    }

    public static string Describe()
    {
        int on = 0, shadows = 0, lit = 0;
        foreach (var l in Lamps) { if (l.Want) on++; if (l.Shadow && l.Want) shadows++; }
        foreach (var l in Lanterns.Values) if (l.Lit) lit++;
        // (Where the windows near the view are: the middle of those within 12 units of it.)
        var mid = Vector3.zero;
        int nm = 0;
        var f = View.Focus;
        foreach (var sp in Spots) { float dx = sp.Pos.x - f.x, dz = sp.Pos.z - f.z; if (dx * dx + dz * dz < 144f) { mid += sp.Pos; nm++; } }
        if (nm > 0) mid /= nm;
        return $"night {Level:0.00}: {Spots.Count} windows (those near the view around {mid.x:0.0} {mid.z:0.0}), {on} lit of {_inView} in view ({_dim} dark, {shadows} with shadows), {lit} lanterns of {Lanterns.Count}";
    }

    public static void Restore()
    {
        foreach (var (m, f) in Glows) if (m != null) m.SetFloat(EmissionFactor, f);
        _appliedGlow = -1f;
        foreach (var l in Lamps) if (l.Go != null) Object.Destroy(l.Go);
        Lamps.Clear();
        Shines.Clear();
        foreach (var l in Lanterns.Values) Drop(l);
        Lanterns.Clear();
    }
}
