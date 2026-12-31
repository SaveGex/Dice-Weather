using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering.HighDefinition;
using Object = UnityEngine.Object;

namespace Weather;

// Night: the windows of the houses glow brighter (the game's own glowing palette cells, turned up), the houses nearest
// the view throw a warm light around them, and a low mist rises in which those lights glow. All of it fades in at dusk
// and out at dawn with the clock of the day.
internal static class Night
{
    public static float Level { get; private set; }
    public static float MistAmount => Plugin.NightMist.Value && Plugin.DayNight.Value ? Level * 0.3f : 0f;
    public static bool WantsMist => MistAmount > 0.03f;
    public static float Lumens = 70f;

    static readonly List<(Material M, float Factor)> Glows = new();
    static readonly HashSet<int> Seen = new();
    static float _nextScan, _appliedGlow = -1f, _nextPlace;
    static readonly int EmissionFactor = Shader.PropertyToID("_EmissionFactor");

    const int MaxLights = 10;
    static readonly List<(GameObject Go, Light L, HDAdditionalLightData Hd, float Size, float Phase)> Lamps = new();
    static readonly List<(Vector3 At, float Size)> Houses = new();

    public static void Frame(float dt, float t)
    {
        Level = Mathf.MoveTowards(Level, Plugin.NightLights.Value || Plugin.NightMist.Value ? Day.NightLevel : 0f, dt * 0.5f);
        bool lights = Plugin.NightLights.Value && Level > 0.02f;
        if (!lights) { if (_appliedGlow > 0f || Lamps.Count > 0) Restore(); return; }
        if (t > _nextScan) { _nextScan = t + 8f; Scan(); }
        // The windows: up to twice as bright at full night.
        if (Mathf.Abs(Level - _appliedGlow) > 0.01f)
        {
            _appliedGlow = Level;
            foreach (var (m, f) in Glows) if (m != null) m.SetFloat(EmissionFactor, f * (1f + 1.1f * Level));
        }
        if (t > _nextPlace) { _nextPlace = t + 1.5f; Place(); }
        for (int i = 0; i < Lamps.Count; i++)
        {
            var (go, l, hd, size, phase) = Lamps[i];
            if (go == null || !go.activeSelf) continue;
            // A gentle flicker, like a hearth behind the window.
            float flicker = 0.9f + 0.1f * Mathf.Sin(t * 2.3f + phase) * Mathf.Sin(t * 3.7f + phase * 2f);
            hd.intensity = Lumens * Level * size * flicker;
        }
    }

    // The glowing materials of the buildings, with what the game gives them.
    static void Scan()
    {
        foreach (var g in Ground.All)
        {
            var b = g.transform.Find("Buildings");
            if (b == null) continue;
            foreach (var r in b.GetComponentsInChildren<MeshRenderer>(false))
            {
                var m = r.sharedMaterial;
                if (m == null || !m.HasProperty(EmissionFactor)) continue;
                if (!Seen.Add(m.GetInstanceID())) continue;
                float f = m.GetFloat(EmissionFactor);
                if (f > 0.001f) Glows.Add((m, f));
            }
        }
        _appliedGlow = -1f;
    }

    // Warm lights at the houses nearest the middle of the view.
    static void Place()
    {
        Houses.Clear();
        var focus = View.Focus;
        float reach = Mathf.Clamp(View.Wide * 0.55f, 12f, 60f);
        foreach (var g in Ground.All)
        {
            var b = g.transform.Find("Buildings");
            if (b == null) continue;
            for (int i = 0; i < b.childCount; i++)
            {
                var c = b.GetChild(i);
                if (!c.gameObject.activeInHierarchy) continue;
                Vector3 p = c.position;
                if (Mathf.Abs(p.x - focus.x) > reach || Mathf.Abs(p.z - focus.z) > reach) continue;
                var r = c.GetComponentInChildren<MeshRenderer>();
                if (r == null) continue;
                var bounds = r.bounds;
                float size = Mathf.Clamp(bounds.extents.magnitude, 0.4f, 2.5f);
                if (size < 0.45f) continue;
                Houses.Add((new Vector3(bounds.center.x, bounds.min.y + bounds.size.y * 0.45f, bounds.center.z), size));
            }
        }
        Houses.Sort((a, b) => ((a.At - focus).sqrMagnitude).CompareTo((b.At - focus).sqrMagnitude));
        for (int i = 0; i < MaxLights; i++)
        {
            if (i >= Houses.Count) { if (i < Lamps.Count && Lamps[i].Go != null && Lamps[i].Go.activeSelf) Lamps[i].Go.SetActive(false); continue; }
            if (i >= Lamps.Count)
            {
                var go = new GameObject("dice-weather-house-light");
                Object.DontDestroyOnLoad(go);
                var hd = go.AddHDLight(HDLightTypeAndShape.Point);
                var l = go.GetComponent<Light>();
                hd.color = new Color(1f, 0.68f, 0.38f);
                hd.intensity = 0f;
                hd.volumetricDimmer = 3f;
                l.shadows = LightShadows.None;
                Lamps.Add((go, l, hd, 1f, Random.value * 10f));
            }
            var (lg, ll, lhd, _, ph) = Lamps[i];
            var (at, s) = Houses[i];
            lg.transform.position = at;
            lhd.range = 2.2f + s * 1.6f;
            Lamps[i] = (lg, ll, lhd, s, ph);
            if (!lg.activeSelf) lg.SetActive(true);
        }
    }

    public static void Restore()
    {
        foreach (var (m, f) in Glows) if (m != null) m.SetFloat(EmissionFactor, f);
        _appliedGlow = -1f;
        foreach (var l in Lamps) if (l.Go != null) Object.Destroy(l.Go);
        Lamps.Clear();
    }
}
