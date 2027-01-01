using System;
using System.Collections.Generic;
using DiceKingdoms.Game;
using DiceKingdoms.Interface;
using UnityEngine;
using UnityEngine.Rendering.HighDefinition;
using Object = UnityEngine.Object;

namespace Weather;

// Fire that burns and lights what is round it. The game sets fires on a damaged building and has a fire disaster, but
// shows only their smoke: each gets tongues of flame licking up, embers, now and then a flare, and a warm flickering
// light, the nearest few with real shadows. By day the light is weaker against the sun but still there.
internal static class Fires
{
    sealed class Blaze
    {
        public Vector3 At;
        public float Heat, Fade, Want, Phase, Flare, NextFlare, Emit, LitFade;
        public bool Seen, Lit, Shadow;
        public GameObject Go;
        public Light L;
        public HDAdditionalLightData Hd;
    }

    const int MaxLit = 16, MaxShadows = 3;
    public static float Lumens = 260f;            // test command firelm N
    static readonly List<Blaze> Blazes = new();
    static readonly List<(Vector3 At, float Heat)> Found = new();
    static readonly List<(float D, Blaze B)> Order = new();
    static float _next;
    static readonly System.Random R = new();
    static float Rnd => (float)R.NextDouble();
    public static int Burning { get; private set; }

    // The fires burning now: where, and how strongly (for the puddles to mirror).
    public static void Glows(List<(Vector3 At, float Power)> into)
    {
        foreach (var b in Blazes) if (b.Fade > 0.02f) into.Add((b.At + new Vector3(0f, 0.2f, 0f), b.Heat * b.Fade * (1f + b.Flare * 0.5f)));
    }

    public static void Frame(float dt, float t)
    {
        if (!Plugin.FireLight.Value) { if (Blazes.Count > 0) Restore(); return; }
        if (t > _next) { _next = t + 0.7f; Plugin.Try("fires", Collect); }
        if (Blazes.Count == 0) return;
        float dark = Day.NightLevel;
        for (int i = Blazes.Count - 1; i >= 0; i--)
        {
            var b = Blazes[i];
            b.Fade = Mathf.MoveTowards(b.Fade, b.Want, dt * (b.Want > b.Fade ? 1.5f : 0.6f));
            if (b.Fade <= 0f && b.Want <= 0f) { Drop(b); Blazes.RemoveAt(i); continue; }
            if (t > b.NextFlare)
            {
                // A flare: the fire catches something and leaps up for a moment.
                b.Flare = 0.6f + Rnd * 0.6f;
                b.NextFlare = t + 1.2f + Rnd * 3.5f;
                if (Near(b.At)) for (int k = 0; k < 10 * b.Heat; k++) Tongue(b, 1.6f);
            }
            b.Flare = Mathf.MoveTowards(b.Flare, 0f, dt * 2.2f);
            if (Near(b.At))
            {
                b.Emit += dt * 36f * b.Heat * b.Fade * (1f + b.Flare);
                while (b.Emit >= 1f) { b.Emit -= 1f; Tongue(b, 1f + b.Flare * 0.6f); }
                if (Rnd < dt * 2.5f * b.Heat * b.Fade)
                    Bits.Ember(b.At + new Vector3((Rnd - 0.5f) * 0.2f, 0.15f + Rnd * 0.15f, (Rnd - 0.5f) * 0.2f),
                        new Vector3((Rnd - 0.5f) * 0.8f, 1.1f + Rnd * 1.1f, (Rnd - 0.5f) * 0.8f), 1.2f + Rnd * 0.8f);
            }
            if (b.Hd == null || b.Go == null) continue;
            // A light given up (off the screen, or more fires than lights) fades out rather than going out at once.
            b.LitFade = Mathf.MoveTowards(b.LitFade, b.Lit ? 1f : 0f, dt * 2.5f);
            if (b.LitFade <= 0f) { if (b.Go.activeSelf) b.Go.SetActive(false); continue; }
            if (!b.Go.activeSelf) b.Go.SetActive(true);
            float n = Noise.Perlin(t * 6.5f, b.Phase) * 0.6f + Noise.Perlin(t * 15f, b.Phase + 3.7f) * 0.4f;
            b.Hd.intensity = Lumens * b.Heat * (0.45f + 0.55f * dark) * (0.55f + 0.8f * n) * (1f + b.Flare * 0.9f) * b.Fade * b.LitFade;
            // The light dances a little with the flames, so the shadows move.
            b.Go.transform.position = b.At + new Vector3((Noise.Perlin(t * 2.7f, b.Phase + 9f) - 0.5f) * 0.12f, 0.32f + 0.08f * n, (Noise.Perlin(t * 2.9f, b.Phase + 21f) - 0.5f) * 0.12f);
        }
        Burning = Blazes.Count;
    }

    static bool Near(Vector3 p) => Mathf.Abs(p.x - View.Focus.x) < View.Wide * 0.6f + 6f && Mathf.Abs(p.z - View.Focus.z) < View.Wide * 0.6f + 6f;

    static void Tongue(Blaze b, float big)
    {
        float spread = 0.12f + 0.08f * b.Heat;
        var at = b.At + new Vector3((Rnd - 0.5f) * 2f * spread, Rnd * 0.06f, (Rnd - 0.5f) * 2f * spread);
        float c = Rnd;
        byte cell = c < 0.42f ? Cells.YellowLight : c < 0.84f ? Cells.OrangeLight : Cells.RedLight;
        Bits.Flame(at, new Vector3((Rnd - 0.5f) * 0.3f, 0.35f + Rnd * 0.45f, (Rnd - 0.5f) * 0.3f), cell,
            (0.07f + Rnd * 0.07f) * big * (0.8f + 0.2f * b.Heat), 0.45f + Rnd * 0.45f);
    }

    // The fires the game has lit: on damaged buildings (the fires under each one's fires holder) and its fire disaster.
    static void Collect()
    {
        Found.Clear();
        foreach (var bv in Object.FindObjectsOfType<BuildingVisual>())
        {
            if (bv == null) continue;
            var holder = bv.firesHolder;
            if (holder == null || !holder.gameObject.activeInHierarchy) continue;
            for (int i = 0; i < holder.childCount; i++)
            {
                var c = holder.GetChild(i);
                if (!c.gameObject.activeInHierarchy) continue;
                var ps = c.GetComponent<ParticleSystem>();
                if (ps != null && !ps.isEmitting) continue;
                Add(c.position, 0.7f);
            }
        }
        foreach (var fv in Object.FindObjectsOfType<FireVisual>())
        {
            if (fv == null || !fv.gameObject.activeInHierarchy) continue;
            var ps = fv.particles;
            if (ps != null && !ps.isEmitting) continue;
            Add(ps != null ? ps.transform.position : fv.transform.position, 1f);
        }
        foreach (var b in Blazes) b.Seen = false;
        foreach (var (at, heat) in Found)
        {
            Blaze best = null;
            float bd = 0.36f;
            foreach (var b in Blazes) { if (b.Seen) continue; float d = (b.At - at).sqrMagnitude; if (d < bd) { bd = d; best = b; } }
            if (best == null) { best = new Blaze { At = at, Phase = Rnd * 50f, NextFlare = Time.time + 0.5f + Rnd * 2f }; Blazes.Add(best); }
            best.At = at; best.Heat = heat; best.Seen = true; best.Want = 1f;
        }
        foreach (var b in Blazes) if (!b.Seen) b.Want = 0f;
        // Lights for the fires whose light reaches the screen, the hottest and most central first (one lit already keeps
        // its light against one about as good), shadows for the first few of those.
        var cam = View.Cam;
        if (cam == null) return;
        float perUnit = 1f / (2f * MathF.Tan(cam.fieldOfView * 0.5f * Mathf.Deg2Rad)), aspect = Mathf.Max(0.1f, cam.aspect);
        Order.Clear();
        foreach (var b in Blazes)
        {
            if (b.Want <= 0f && b.Fade <= 0f) continue;
            Vector3 vp = cam.WorldToViewportPoint(b.At);
            float r = vp.z > 0.05f ? (3.2f + 1.3f * b.Heat) * perUnit / vp.z : 1f;
            if (vp.z <= 0f || vp.x < -r / aspect || vp.x > 1f + r / aspect || vp.y < -r || vp.y > 1f + r) { Light(b, false, false); continue; }
            float centre = 2f * Mathf.Max(Mathf.Abs(vp.x - 0.5f), Mathf.Abs(vp.y - 0.5f));
            float worth = (0.3f + b.Heat) * (0.15f + 0.85f * (1f - Mathf.SmoothStep(0f, 1f, (centre - 0.55f) / (0.5f + r * 2f))));
            if (b.Lit) worth *= 1.4f;
            Order.Add((-worth, b));
        }
        Order.Sort((a, c) => a.D.CompareTo(c.D));
        for (int k = 0; k < Order.Count; k++) Light(Order[k].B, k < MaxLit, k < MaxShadows);
    }

    // Fires close together (a building's several) are one blaze, hotter.
    static void Add(Vector3 at, float heat)
    {
        for (int i = 0; i < Found.Count; i++)
        {
            var f = Found[i];
            if ((f.At - at).sqrMagnitude < 0.45f * 0.45f)
            {
                float h = f.Heat + heat;
                Found[i] = ((f.At * f.Heat + at * heat) / h, Mathf.Min(2f, h));
                return;
            }
        }
        Found.Add((at, heat));
    }

    static void Light(Blaze b, bool on, bool shadow)
    {
        if (!on)
        {
            // (Faded out and switched off in Frame.)
            b.Lit = false;
            return;
        }
        if (b.Go == null)
        {
            b.Go = new GameObject("dice-weather-fire-light");
            Object.DontDestroyOnLoad(b.Go);
            b.Hd = b.Go.AddHDLight(HDLightTypeAndShape.Point);
            b.L = b.Go.GetComponent<Light>();
            b.Hd.color = new Color(1f, 0.5f, 0.2f);
            b.Hd.intensity = 0f;
            b.Hd.volumetricDimmer = 1.5f;
            b.Hd.shadowNearPlane = 0.05f;
            b.L.shadows = LightShadows.None;
            b.Go.transform.position = b.At + Vector3.up * 0.32f;
        }
        b.Hd.range = 3.2f + 1.3f * b.Heat;
        if (!b.Go.activeSelf) b.Go.SetActive(true);
        b.Lit = true;
        if (b.Shadow != shadow)
        {
            b.Shadow = shadow;
            b.L.shadows = shadow ? LightShadows.Soft : LightShadows.None;
            if (shadow) { b.Hd.SetShadowResolutionOverride(true); b.Hd.SetShadowResolution(512); }
        }
    }

    static void Drop(Blaze b)
    {
        if (b.Go != null) Object.Destroy(b.Go);
        b.Go = null;
        b.Lit = false;
    }

    // Test: set the game's own fires on the building nearest the view (health 0..1: the lower, the more fires).
    public static string Test(float health)
    {
        BuildingVisual best = null;
        float bd = float.MaxValue;
        foreach (var bv in Object.FindObjectsOfType<BuildingVisual>())
        {
            if (bv == null || !bv.gameObject.activeInHierarchy) continue;
            Vector3 d = (Vector3)bv.transform.position - View.Focus; d.y = 0f;
            if (d.sqrMagnitude < bd) { bd = d.sqrMagnitude; best = bv; }
        }
        if (best == null) return "no building";
        best.SetFires(health);
        var sb = new System.Text.StringBuilder($"fires set on {best.name} at {best.transform.position} (health {health}):");
        var h = best.firesHolder;
        if (h == null) sb.Append(" no holder");
        else
        {
            sb.Append($" holder {(h.gameObject.activeInHierarchy ? "on" : "off")} {h.childCount} children:");
            for (int i = 0; i < h.childCount; i++)
            {
                var c = h.GetChild(i);
                var ps = c.GetComponent<ParticleSystem>();
                sb.Append($" [{c.name} {(c.gameObject.activeSelf ? "on" : "off")}{(ps != null ? $" playing {ps.isPlaying} emitting {ps.isEmitting} n {ps.particleCount}" : "")} kids {c.childCount}]");
            }
        }
        return sb.ToString();
    }

    public static string Describe() => $"fires {Blazes.Count} ({Order.Count} in view), found {Found.Count}";

    public static void Restore()
    {
        foreach (var b in Blazes) Drop(b);
        Blazes.Clear();
        Burning = 0;
    }
}
