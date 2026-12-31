using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.HighDefinition;
using Object = UnityEngine.Object;

namespace Weather;

// Rain, lightning and gusts under the storms. Rain is clear streaks of water blown by the wind (see Rain);
// lightning is a jagged glowing bolt from the cloud base with branches and a flash of light, and when it hits a tree or
// a building that thing crackles with sparks and glows for a moment (nothing is harmed). Strikes come at the same
// moments and places for every player (each storm plans its own, see Thunder).
internal static class Storm
{
    public static float Raining { get; private set; }
    // Where drops are being made (the water of the ground there comes from the drops that land), and how much water
    // each drop brings, so that on average it is the same as the rain's own rate.
    public static Vector3 DropCentre { get; private set; }
    public static float DropHalf { get; private set; }
    public static float DropShare { get; private set; }
    static float _carry, _streakCarry;
    static readonly System.Random R = new();
    static float Rnd => (float)R.NextDouble();


    static GameObject _boltGo;
    static Mesh _boltMesh;
    static MeshRenderer _boltR;
    static MaterialPropertyBlock _boltBlock;
    static float _boltStart = -9f;
    static GameObject _flashGo;
    static Light _flash;
    static HDAdditionalLightData _flashHd;

    sealed class Shock
    {
        public List<Renderer> Rs = new();
        public Bounds B;
        public float Start, End;
    }
    static readonly List<Shock> Shocks = new();
    static MaterialPropertyBlock _shockBlock;
    static readonly int EmissionPalette = Shader.PropertyToID("_EmissionPalette"), EmissionTint = Shader.PropertyToID("_EmissionTint"), EmissionFactor = Shader.PropertyToID("_EmissionFactor");
    public static int Strikes;
    // The game lights its world with a sun of about 2 lux: a flash of a few lux nearby is plenty.
    public static float FlashLumens = 1500f;

    public static void Frame(float dt, float t)
    {
        Raining = Plugin.Rain.Value ? Sky.RainLevel : 0f;
        DropHalf = 0f;
        if (Raining > 0.01f) Rain(dt);
        Gusts(dt);
        Bolt(t);
        MiniFrame(t);
        Shocks_(t);
    }

    // ---- rain ----

    static void Rain(float dt)
    {
        var focus = View.Focus;
        float t = Time.time;
        float half = Mathf.Clamp(View.Height * 0.6f, 8f, 30f);
        // The drops fill the air from the ground up to the cloud base, or to just below the camera when it is lower.
        var cam = View.Cam;
        float camY = cam != null ? ((Vector3)cam.transform.position).y : 40f;
        float top = Mathf.Clamp(camY - 3f, 10f, Thunder.CloudBase - 2f);
        float near = Thunder.RainNear(focus, half, t), boost = Mathf.Lerp(1f, 2.2f, (top - 10f) / (Thunder.CloudBase - 12f));
        float rate = near * 5000f * (half * half) / (30f * 30f) * boost;
        // Candidates per unit of ground a second; each is kept as often as it rains there.
        float density = rate / (4f * half * half);
        DropCentre = focus; DropHalf = half;
        DropShare = density > 1e-4f ? Wet.RainRate / density : 0f;
        _carry += rate * dt;
        int n = (int)_carry;
        _carry -= n;
        n = Math.Min(n, Math.Max(0, Weather.Rain.FreeCount - 300));
        for (int i = 0; i < n; i++)
        {
            var at = focus + new Vector3((Rnd * 2f - 1f) * half, 0f, (Rnd * 2f - 1f) * half);
            // Only under a storm, thinning out toward its edge.
            if (Rnd > Thunder.RainAt(at, t)) continue;
            // Born anywhere up the column (the upper ones die later, at the ground, the same as the rest).
            // Born upwind of where it is to land, as far as the wind will carry it on the way down.
            float fall = 8.5f + Rnd * 2f, h = Rnd < 0.45f ? 6f + Rnd * 4f : 6f + Rnd * (top - 6f);
            var w = Wind.At(at, t) * 3f;
            Ground.Height(at, out float gy, out _);
            var from = at - new Vector3(w.x, 0f, w.z) * (h / fall);
            Weather.Rain.Drop(new Vector3(from.x, gy + h, from.z), fall, gy);
        }
    }

    // Ahead of and inside a storm, streaks of wind race low over the land and the sea.
    static void Gusts(float dt)
    {
        if (!Plugin.Gusts.Value) return;
        float level = Mathf.Max(Sky.StormLevel, Sky.RainLevel * 0.4f);
        Wind.Storm = level;
        if (level < 0.2f || !Plugin.Rain.Value && !Plugin.Clouds.Value) return;
        _streakCarry += level * 14f * dt;
        int n = (int)_streakCarry;
        _streakCarry -= n;
        var focus = View.Focus;
        float half = Mathf.Clamp(View.Height * 0.9f, 10f, 40f);
        for (int i = 0; i < n; i++)
        {
            var at = focus + new Vector3((Rnd * 2f - 1f) * half, 0f, (Rnd * 2f - 1f) * half);
            Ground.Height(at, out float gy, out _);
            var w = Wind.At(at, Time.time);
            var vel = (w.sqrMagnitude > 1e-4f ? w.normalized : Wind.Dir) * (14f + Rnd * 8f) + Vector3.up * (Rnd - 0.5f) * 0.6f;
            Weather.Rain.Streak(new Vector3(at.x, gy + 0.4f + Rnd * 1.2f, at.z), vel, 0.9f + Rnd * 0.6f);
        }
    }

    // ---- lightning ----

    public static void TestBolt(Vector3 at) => Strike(at, Rnd);
    public static void StrikeAt(Vector3 at) => Strike(at, Rnd);

    // Lightning seeks the tallest thing near where it comes down: a building or a tree, else the ground or the sea.
    static void Strike(Vector3 at, float pick)
    {
        Strikes++;
        // The flash is seen from well beyond the screen, fading with distance.
        var fromView = at - View.Focus; fromView.y = 0f;
        float near = Mathf.Max(8f, View.Height * 0.8f);
        Haze.Flash(Mathf.Clamp01(1.4f - fromView.magnitude / (near * 2.2f)) * (0.55f + 0.45f * Sky.StormLevel));
        Transform best = null;
        float bestD = 4f * 4f;
        foreach (var g in Ground.All)
        {
            Vector3 o = g.transform.position;
            var size = g.size;
            if (at.x < o.x - 5f || at.z < o.z - 5f || at.x > o.x + size.x + 5f || at.z > o.z + size.y + 5f) continue;
            foreach (var parent in new[] { g.transform.Find("Buildings"), g.natureParent })
            {
                if (parent == null) continue;
                for (int i = 0; i < parent.childCount; i++)
                {
                    var c = parent.GetChild(i);
                    if (!c.gameObject.activeInHierarchy) continue;
                    string n = c.name.ToLowerInvariant();
                    if (parent != g.natureParent || n.StartsWith("tree") || n.Contains("fir") || n.Contains("pine") || n.Contains("palm"))
                    {
                        Vector3 p = c.position;
                        float d = (p.x - at.x) * (p.x - at.x) + (p.z - at.z) * (p.z - at.z);
                        // Buildings draw it a little more than trees.
                        if (parent != g.natureParent) d *= 0.7f;
                        if (d < bestD) { bestD = d; best = c; }
                    }
                }
            }
        }
        Vector3 hit;
        Bounds bounds = default;
        var rs = new List<Renderer>();
        if (best != null)
        {
            bool any = false;
            foreach (var r in best.GetComponentsInChildren<MeshRenderer>(false))
            {
                if (r == null) continue;
                if (!any) { bounds = r.bounds; any = true; } else bounds.Encapsulate(r.bounds);
                rs.Add(r);
            }
            hit = any ? new Vector3(bounds.center.x, bounds.max.y, bounds.center.z) : (Vector3)best.position;
        }
        else
        {
            Ground.Height(at, out float gy, out _);
            hit = new Vector3(at.x, gy, at.z);
        }
        MakeBolt(hit, pick);
        if (rs.Count > 0) Electrify(rs, bounds);
        else if (View.Visible(hit, 2f))
            for (int i = 0; i < 24; i++) Bits.Spark(hit + Vector3.up * 0.05f, Rand.OnSphere() * (1.5f + Rnd * 2f) + Vector3.up * 1.5f, 0.4f + Rnd * 0.3f);
    }

    // A jagged bolt from high in the clouds down to the hit, with a few branches, as camera-facing ribbons.
    static void MakeBolt(Vector3 hit, float pick)
    {
        if (_boltGo == null)
        {
            var paper = Ground.Paper();
            if (paper == null) return;
            _boltGo = new GameObject("dice-weather-bolt");
            Object.DontDestroyOnLoad(_boltGo);
            _boltMesh = new Mesh { name = "dice-weather-bolt" };
            _boltMesh.MarkDynamic();
            _boltGo.AddComponent<MeshFilter>().sharedMesh = _boltMesh;
            _boltR = _boltGo.AddComponent<MeshRenderer>();
            _boltR.sharedMaterial = paper;
            _boltR.shadowCastingMode = ShadowCastingMode.Off;
            _boltBlock = new MaterialPropertyBlock();
            Bits.Glow(_boltBlock, new Color(0.8f, 0.88f, 1f), 40f);
            _boltR.SetPropertyBlock(_boltBlock);
            _flashGo = new GameObject("dice-weather-flash");
            Object.DontDestroyOnLoad(_flashGo);
            _flashHd = _flashGo.AddHDLight(HDLightTypeAndShape.Point);
            _flash = _flashGo.GetComponent<Light>();
            _flashHd.color = new Color(0.8f, 0.86f, 1f);
            _flashHd.range = 30f;
            _flashHd.intensity = 0f;
        }
        var cam = View.Cam;
        Vector3 camPos = cam != null ? (Vector3)cam.transform.position : hit + Vector3.up * 30f;
        // From the cloud base, high above the picture.
        var top = new Vector3(hit.x + (Rnd - 0.5f) * 10f, Thunder.CloudBase - 2f - Rnd * 4f, hit.z + (Rnd - 0.5f) * 10f);
        var verts = new List<Vector3>();
        var tris = new List<int>();
        var main = Jag(top, hit, 7, (top - hit).magnitude * 0.07f);
        Ribbon(main, 0.11f, camPos, verts, tris);
        int branches = 2 + (int)(pick * 3f);
        for (int b = 0; b < branches; b++)
        {
            int from = main.Count / 3 + R.Next(Math.Max(1, main.Count / 2));
            var start = main[from];
            var end = start + new Vector3((Rnd - 0.5f) * 8f, -(3f + Rnd * 6f), (Rnd - 0.5f) * 8f);
            Ribbon(Jag(start, end, 4, 0.9f), 0.05f, camPos, verts, tris);
        }
        _boltMesh.Clear();
        _boltMesh.vertices = new Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppStructArray<UnityEngine.Vector3>(verts.Count);
        var gv = _boltMesh.vertices;
        for (int i = 0; i < verts.Count; i++) gv[i] = verts[i];
        _boltMesh.vertices = gv;
        var norms = new Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppStructArray<UnityEngine.Vector3>(verts.Count);
        var nrm = (camPos - hit).normalized;
        for (int i = 0; i < verts.Count; i++) norms[i] = nrm;
        _boltMesh.normals = norms;
        var uvs = new Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppStructArray<UnityEngine.Vector2>(verts.Count);
        var w = Cells.Uv(Cells.White);
        for (int i = 0; i < verts.Count; i++) uvs[i] = w;
        _boltMesh.uv = uvs;
        _boltMesh.triangles = new Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppStructArray<int>(tris.ToArray());
        _boltMesh.RecalculateBounds();
        _boltStart = Time.time;
        _boltR.enabled = true;
        _flashGo.transform.position = hit + Vector3.up * 6f;
        _flash.enabled = true;
        _flashHd.intensity = FlashLumens;
    }

    static List<Vector3> Jag(Vector3 a, Vector3 b, int levels, float spread)
    {
        var pts = new List<Vector3> { a, b };
        float s = spread;
        for (int l = 0; l < levels; l++)
        {
            var next = new List<Vector3>(pts.Count * 2);
            for (int i = 0; i < pts.Count - 1; i++)
            {
                next.Add(pts[i]);
                var mid = (pts[i] + pts[i + 1]) * 0.5f + new Vector3((Rnd - 0.5f) * s, (Rnd - 0.5f) * s * 0.4f, (Rnd - 0.5f) * s);
                next.Add(mid);
            }
            next.Add(pts[pts.Count - 1]);
            pts = next;
            s *= 0.55f;
        }
        return pts;
    }

    static void Ribbon(List<Vector3> pts, float width, Vector3 camPos, List<Vector3> verts, List<int> tris)
    {
        for (int i = 0; i < pts.Count - 1; i++)
        {
            var a = pts[i]; var b = pts[i + 1];
            var side = Vector3.Cross(b - a, a - camPos).normalized * width * (1f - 0.5f * i / pts.Count);
            int k = verts.Count;
            verts.Add(a - side); verts.Add(a + side); verts.Add(b + side); verts.Add(b - side);
            tris.Add(k); tris.Add(k + 1); tris.Add(k + 2); tris.Add(k); tris.Add(k + 2); tris.Add(k + 3);
            tris.Add(k); tris.Add(k + 2); tris.Add(k + 1); tris.Add(k); tris.Add(k + 3); tris.Add(k + 2);
        }
    }

    // The bolt flickers: on, a gap, on again, then gone; the light flashes with it.
    static void Bolt(float t)
    {
        if (_boltR == null) return;
        float age = t - _boltStart;
        bool on = age < 0.09f || (age > 0.13f && age < 0.2f) || (age > 0.26f && age < 0.3f);
        if (_boltR.enabled != on) _boltR.enabled = on;
        float flash = age < 0.32f ? (on ? 1f : 0.35f) * (1f - age / 0.4f) : 0f;
        _flashHd.intensity = flash * FlashLumens;
        if (_flash.enabled != flash > 0f) _flash.enabled = flash > 0f;
    }

    // ---- small lightning inside a twister ----

    static GameObject _miniGo, _miniLightGo;
    static Mesh _miniMesh;
    static MeshRenderer _miniR;
    static Light _miniLight;
    static HDAdditionalLightData _miniHd;
    static float _miniStart = -9f;

    public static void MiniBolt(Vector3 a, Vector3 b)
    {
        if (_miniGo == null)
        {
            var paper = Ground.Paper();
            if (paper == null) return;
            _miniGo = new GameObject("dice-weather-twister-lightning");
            Object.DontDestroyOnLoad(_miniGo);
            _miniMesh = new Mesh { name = "dice-weather-twister-lightning" };
            _miniMesh.MarkDynamic();
            _miniGo.AddComponent<MeshFilter>().sharedMesh = _miniMesh;
            _miniR = _miniGo.AddComponent<MeshRenderer>();
            _miniR.sharedMaterial = paper;
            _miniR.shadowCastingMode = ShadowCastingMode.Off;
            var block = new MaterialPropertyBlock();
            Bits.Glow(block, new Color(0.75f, 0.85f, 1f), 30f);
            _miniR.SetPropertyBlock(block);
            _miniLightGo = new GameObject("dice-weather-twister-flash");
            Object.DontDestroyOnLoad(_miniLightGo);
            _miniHd = _miniLightGo.AddHDLight(HDLightTypeAndShape.Point);
            _miniLight = _miniLightGo.GetComponent<Light>();
            _miniHd.color = new Color(0.75f, 0.84f, 1f);
            _miniHd.range = 12f;
            _miniHd.intensity = 0f;
        }
        var cam = View.Cam;
        Vector3 camPos = cam != null ? (Vector3)cam.transform.position : a + Vector3.up * 30f;
        var verts = new List<Vector3>();
        var tris = new List<int>();
        var main = Jag(a, b, 4, (b - a).magnitude * 0.18f);
        Ribbon(main, 0.045f, camPos, verts, tris);
        if (Rnd < 0.6f)
        {
            var start = main[main.Count / 2];
            Ribbon(Jag(start, start + new Vector3((Rnd - 0.5f) * 3f, (Rnd - 0.5f) * 3f, (Rnd - 0.5f) * 3f), 3, 0.5f), 0.025f, camPos, verts, tris);
        }
        Fill(_miniMesh, verts, tris, camPos, a);
        _miniStart = Time.time;
        _miniR.enabled = true;
        _miniLightGo.transform.position = (a + b) * 0.5f;
        _miniLight.enabled = true;
    }

    static void MiniFrame(float t)
    {
        if (_miniR == null) return;
        float age = t - _miniStart;
        bool on = age < 0.07f || (age > 0.11f && age < 0.16f);
        if (_miniR.enabled != on) _miniR.enabled = on;
        float flash = age < 0.18f ? (on ? 1f : 0.3f) : 0f;
        _miniHd.intensity = flash * FlashLumens * 0.12f;
        if (_miniLight.enabled != flash > 0f) _miniLight.enabled = flash > 0f;
    }

    static void Fill(Mesh mesh, List<Vector3> verts, List<int> tris, Vector3 camPos, Vector3 at)
    {
        mesh.Clear();
        var gv = new Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppStructArray<UnityEngine.Vector3>(verts.Count);
        for (int i = 0; i < verts.Count; i++) gv[i] = verts[i];
        mesh.vertices = gv;
        var norms = new Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppStructArray<UnityEngine.Vector3>(verts.Count);
        var nrm = (camPos - at).normalized;
        for (int i = 0; i < verts.Count; i++) norms[i] = nrm;
        mesh.normals = norms;
        var uvs = new Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppStructArray<UnityEngine.Vector2>(verts.Count);
        var w = Cells.Uv(Cells.White);
        for (int i = 0; i < verts.Count; i++) uvs[i] = w;
        mesh.uv = uvs;
        mesh.triangles = new Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppStructArray<int>(tris.ToArray());
        mesh.RecalculateBounds();
    }

    // ---- a struck thing crackles ----

    static void Electrify(List<Renderer> rs, Bounds b)
    {
        var s = new Shock { B = b, Start = Time.time, End = Time.time + 1.6f };
        s.Rs.AddRange(rs);
        Shocks.Add(s);
    }

    static void Shocks_(float t)
    {
        for (int k = Shocks.Count - 1; k >= 0; k--)
        {
            var s = Shocks[k];
            bool over = t > s.End;
            float age = t - s.Start;
            // A flicker that dies away.
            float glow = over ? 0f : (0.5f + 0.5f * Mathf.Sin(age * 47f) * Mathf.Sin(age * 23f + 1f)) * (1f - age / (s.End - s.Start)) * 3f;
            for (int i = 0; i < s.Rs.Count; i++)
            {
                var r = s.Rs[i];
                if (r == null) continue;
                if (over) { Calm(r); continue; }
                _shockBlock ??= new MaterialPropertyBlock();
                _shockBlock.Clear();
                r.GetPropertyBlock(_shockBlock);
                _shockBlock.SetTexture(EmissionPalette, Bits.White());
                _shockBlock.SetColor(EmissionTint, new Color(0.55f, 0.75f, 1f));
                _shockBlock.SetFloat(EmissionFactor, glow);
                r.SetPropertyBlock(_shockBlock);
            }
            if (over) { Shocks.RemoveAt(k); continue; }
            if (View.Visible(s.B.center, s.B.extents.magnitude + 1f))
                for (int i = 0; i < 3; i++)
                {
                    var p = new Vector3(Mathf.Lerp(s.B.min.x, s.B.max.x, Rnd), Mathf.Lerp(s.B.min.y, s.B.max.y, Rnd), Mathf.Lerp(s.B.min.z, s.B.max.z, Rnd));
                    Bits.Spark(p, Rand.OnSphere() * (0.8f + Rnd * 1.5f), 0.2f + Rnd * 0.25f);
                }
        }
    }

    // The glow back to what the material has, leaving the rest of the renderer's block (other mods' palettes) alone.
    static void Calm(Renderer r)
    {
        var m = r.sharedMaterial;
        _shockBlock ??= new MaterialPropertyBlock();
        _shockBlock.Clear();
        r.GetPropertyBlock(_shockBlock);
        if (m != null && m.HasProperty(EmissionFactor)) _shockBlock.SetFloat(EmissionFactor, m.GetFloat(EmissionFactor));
        if (m != null && m.HasProperty(EmissionTint)) _shockBlock.SetColor(EmissionTint, m.GetColor(EmissionTint));
        var tex = m != null && m.HasProperty(EmissionPalette) ? m.GetTexture(EmissionPalette) : null;
        if (tex != null) _shockBlock.SetTexture(EmissionPalette, tex);
        r.SetPropertyBlock(_shockBlock);
    }

    public static void Clear()
    {
        foreach (var s in Shocks)
            foreach (var r in s.Rs) if (r != null) Calm(r);
        Shocks.Clear();
        if (_boltGo != null) Object.Destroy(_boltGo);
        if (_boltMesh != null) Object.Destroy(_boltMesh);
        if (_flashGo != null) Object.Destroy(_flashGo);
        _boltGo = null; _boltMesh = null; _boltR = null; _flashGo = null; _flash = null; _flashHd = null;
        Raining = 0f;
        Wind.Storm = 0f;
        if (_miniGo != null) Object.Destroy(_miniGo);
        if (_miniMesh != null) Object.Destroy(_miniMesh);
        if (_miniLightGo != null) Object.Destroy(_miniLightGo);
        _miniGo = null; _miniMesh = null; _miniR = null; _miniLightGo = null; _miniLight = null; _miniHd = null;
    }
}
