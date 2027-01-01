using System;
using System.Collections.Generic;
using DiceKingdoms.Environment;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.HighDefinition;
using Object = UnityEngine.Object;

namespace Weather;

// One storm: a dark cloud that gathers somewhere over the map, rains, flashes and maybe drops a twister, and dies away
// while it drifts with the wind. Its size, strength, life and the number of its lightning strikes (none to ten) are
// drawn for it from the map and the round.
internal sealed class Cell
{
    public int Id;
    public bool Thunder;
    public float Born, Life, Radius, Power;
    public Vector3 Start, Vel;
    public readonly List<(float Age, Vector3 Off)> Strikes = new();
    public int Next;
    public float TwisterAge = -1f;
    public Vector3 TwisterOff;
    public bool TwisterDone;
    public float NextFlash, Flash;

    // Looks.
    public GameObject Cloud;
    public Material CloudMat;
    public readonly List<(Transform T, Vector3 Scale, float Order, float Phase)> Puffs = new();
    public float LastFade = -1f, LastGrow = -1f;
    public LocalVolumetricFog Shaft;

    public Vector3 Centre(float t) => Start + Vel * (t - Born);
    public float Age(float t) => t - Born;
    public bool Over(float t) => t > Born + Life;
    static float Smooth(float x) => x * x * (3f - 2f * x);

    // 0 -> 1 while it gathers (its first quarter), 1 at its height, -> 0 as it dies away (its last third).
    public float Grown(float t)
    {
        float a = (t - Born) / Life;
        if (a <= 0f || a >= 1f) return 0f;
        return Smooth(Mathf.Clamp01(a / 0.25f)) * Smooth(Mathf.Clamp01((1f - a) / 0.33f));
    }

    // The rain sets in once the cloud has grown and stops a little before it is gone.
    public float Raining(float t)
    {
        float a = (t - Born) / Life;
        if (a <= 0f || a >= 1f) return 0f;
        return Smooth(Mathf.Clamp01((a - 0.14f) / 0.18f)) * Smooth(Mathf.Clamp01((0.9f - a) / 0.25f));
    }
}

// The storms of the map. Each round draws its own, the same on every computer: a stormy round brings one to three
// thunderstorms, a rainy one showers, and now and then a storm builds on an otherwise fine day. A storm lives a minute
// to four, so one may last into the next round. Seen from far up, it is a towering dark cloud at the height of the
// game's own clouds, with an anvil spreading downwind; from closer in, a grey curtain of rain under it, a rougher sea
// with white horses, and its lightning coming down from above the picture.
internal static class Thunder
{
    public static readonly List<Cell> Cells = new();
    public const float CloudBase = 60f;
    public static float DarkHere { get; private set; }
    public static float RainHere { get; private set; }
    public static bool NeedVolumetrics => _shafts > 0;
    static int _shafts, _ids;
    static Mesh _puffMesh;
    static Material _cloudSrc, _waterSrc;
    static Transform _water;
    static float _nextFind;
    static readonly System.Random R = new();
    static float Rnd => (float)R.NextDouble();
    static GameObject _sheetGo;
    static Light _sheet;
    static HDAdditionalLightData _sheetHd;
    static float _sheetLevel;
    public static float SheetNow => _sheetLevel;
    static readonly int ColorTint = Shader.PropertyToID("_ColorTint"), EmissionPalette = Shader.PropertyToID("_EmissionPalette"),
        EmissionTint = Shader.PropertyToID("_EmissionTint"), EmissionFactor = Shader.PropertyToID("_EmissionFactor");

    // ---- the plan ----

    public static void Plan(int round, Kind kind, bool winter)
    {
        var rng = Sky.RandomFor(round, 11);
        float stormy = Plugin.Storminess.Value;
        int thunder = 0, showers = 0;
        switch (kind)
        {
            case Kind.Storm:
                thunder = 1 + (rng.NextDouble() < 0.5 * stormy ? 1 : 0) + (rng.NextDouble() < 0.15 * stormy ? 1 : 0);
                showers = rng.Next(2);
                break;
            case Kind.Rain:
                showers = 1 + rng.Next(2);
                thunder = rng.NextDouble() < 0.2 * stormy ? 1 : 0;
                break;
            case Kind.Clear:
            case Kind.Cloudy:
                thunder = rng.NextDouble() < 0.22 * stormy ? 1 : 0;
                showers = rng.NextDouble() < (kind == Kind.Cloudy ? 0.35 : 0.12) * stormy ? 1 : 0;
                break;
        }
        // Winter has the snow of Dice Seasons instead; the first round starts fine.
        if (winter || round <= 1) thunder = showers = 0;
        float now = Time.time;
        var dir = Sky.Drift;
        for (int i = 0; i < thunder + showers; i++)
        {
            bool th = i < thunder;
            float U() => (float)rng.NextDouble();
            float life = th ? 80f + 150f * U() : 50f + 90f * U();
            float radius = th ? 15f + 13f * U() : 10f + 9f * U();
            float power = th ? 0.55f + 0.45f * U() : 0.35f + 0.3f * U();
            int strikes = th ? (int)Math.Round((U() + U()) * 5f) : (U() < 0.15f ? 1 : 0);
            float delay = 5f + 170f * U();
            float a = Mathf.Atan2(dir.z, dir.x) + (U() - 0.5f) * 0.9f;
            var vel = new Vector3(Mathf.Cos(a), 0f, Mathf.Sin(a)) * (0.25f + 0.3f * U());
            // Somewhere over the map at the middle of its life.
            float pa = U() * Mathf.PI * 2f, pd = Mathf.Sqrt(U()) * Sky.MapRadius * 0.75f;
            var mid = Sky.MapCentre + new Vector3(Mathf.Cos(pa) * pd, 0f, Mathf.Sin(pa) * pd);
            var c = Make(th, mid - vel * (life * 0.5f), vel, now + delay, life, radius, power);
            for (int k = 0; k < strikes; k++)
            {
                float sa = U() * Mathf.PI * 2f, sd = Mathf.Sqrt(U()) * radius * 0.7f;
                c.Strikes.Add((life * (0.22f + 0.62f * U()), new Vector3(Mathf.Cos(sa) * sd, 0f, Mathf.Sin(sa) * sd)));
            }
            c.Strikes.Sort((x, y) => x.Age.CompareTo(y.Age));
            // A strong storm may drop a twister for a while at its height.
            if (th && power > 0.72f && U() < 0.45f)
            {
                c.TwisterAge = life * (0.35f + 0.25f * U());
                float ta = U() * Mathf.PI * 2f, td = U() * radius * 0.3f;
                c.TwisterOff = new Vector3(Mathf.Cos(ta) * td, 0f, Mathf.Sin(ta) * td);
            }
            Plugin.L.LogInfo($"Round {round}: {(th ? "thunderstorm" : "shower")} in {delay:0} s for {life:0} s, radius {radius:0}, power {power:0.00}, {c.Strikes.Count} strikes{(c.TwisterAge >= 0f ? $", twister at {c.TwisterAge:0} s" : "")}, over {mid.x:0},{mid.z:0}.");
        }
    }

    static Cell Make(bool thunder, Vector3 start, Vector3 vel, float born, float life, float radius, float power)
    {
        var c = new Cell { Id = ++_ids, Thunder = thunder, Start = start, Vel = vel, Born = born, Life = life, Radius = radius, Power = power };
        Cells.Add(c);
        return c;
    }

    // A storm right here, for testing: from its first moment (age 0) or already grown.
    public static Cell Test(Vector3 at, bool thunder, float life, int strikes, float age, bool twister)
    {
        float t = Time.time;
        var vel = Sky.Drift * 0.3f;
        var c = Make(thunder, at - vel * age, vel, t - age, life, thunder ? 24f : 15f, thunder ? 1f : 0.55f);
        for (int k = 0; k < strikes; k++)
        {
            float sa = Rnd * Mathf.PI * 2f, sd = Mathf.Sqrt(Rnd) * c.Radius * 0.6f;
            c.Strikes.Add((Mathf.Max(age + 2f, life * 0.22f) + k * Mathf.Max(1.5f, life * 0.6f / Math.Max(1, strikes)), new Vector3(Mathf.Cos(sa) * sd, 0f, Mathf.Sin(sa) * sd)));
        }
        while (c.Next < c.Strikes.Count && c.Strikes[c.Next].Age < age) c.Next++;
        if (twister) { c.TwisterAge = age + 1f; c.TwisterOff = Vector3.zero; }
        return c;
    }

    // ---- how stormy a place is ----

    // How the storm changes the sea (tunable from the test commands).
    public static float SeaAmp = 0.45f, SeaScale = 0.8f, SeaTime = 0.8f, FoamThr = 0.08f, FoamScale = 2f, FoamTime = 1.5f, SeaDark = 0.35f, SeaLift = 0f;
    public static bool SeaLandSink = false;
    public static void SeaRetune() { _seaApplied = -1f; }

    static float Smooth(float a, float b, float x) { float k = Mathf.Clamp01((x - a) / (b - a)); return k * k * (3f - 2f * k); }

    public static float DarkAt(Vector3 p, float t)
    {
        float best = 0f;
        foreach (var c in Cells)
        {
            float g = c.Grown(t);
            if (g <= 0f) continue;
            var o = c.Centre(t);
            float d = Mathf.Sqrt((p.x - o.x) * (p.x - o.x) + (p.z - o.z) * (p.z - o.z)) / c.Radius;
            best = Mathf.Max(best, g * c.Power * (1f - Smooth(0.55f, 1.6f, d)) * (c.Thunder ? 1f : 0.7f));
        }
        return best;
    }

    // The broken cloud round a storm, well past its darkness: 1 near it, thinning to nothing at nearly three times its
    // size.
    public static float FringeAt(Vector3 p, float t)
    {
        float best = 0f;
        foreach (var c in Cells)
        {
            float g = c.Grown(t);
            if (g <= 0f) continue;
            var o = c.Centre(t);
            float d = Mathf.Sqrt((p.x - o.x) * (p.x - o.x) + (p.z - o.z) * (p.z - o.z)) / c.Radius;
            best = Mathf.Max(best, g * (0.6f + 0.4f * c.Power) * (1f - Smooth(1.3f, 2.8f, d)));
        }
        return best;
    }

    public static float RainAt(Vector3 p, float t)
    {
        float best = 0f;
        foreach (var c in Cells)
        {
            float r = c.Raining(t);
            if (r <= 0f) continue;
            var o = c.Centre(t);
            float dx = p.x - o.x, dz = p.z - o.z;
            float d = Mathf.Sqrt(dx * dx + dz * dz) / c.Radius;
            // A ragged edge.
            d *= 0.9f + 0.25f * Noise.Perlin(Mathf.Atan2(dz, dx) * 1.3f + c.Id * 3.7f, t * 0.05f);
            best = Mathf.Max(best, r * (0.6f + 0.4f * c.Power) * (1f - Smooth(0.5f, 1f, d)));
            // A drizzle past the edge of the rain, under the broken cloud round the storm.
            best = Mathf.Max(best, r * 0.1f * (1f - Smooth(1f, 1.45f, d)));
        }
        return best;
    }

    // The strongest rain anywhere within this distance of a point (to know how many drops to try around the view).
    public static float RainNear(Vector3 p, float reach, float t)
    {
        float best = 0f;
        foreach (var c in Cells)
        {
            float r = c.Raining(t);
            if (r <= 0f) continue;
            var o = c.Centre(t);
            float d = Mathf.Sqrt((p.x - o.x) * (p.x - o.x) + (p.z - o.z) * (p.z - o.z));
            if (d < c.Radius * 1.45f + reach * 1.42f) best = Mathf.Max(best, r * (0.6f + 0.4f * c.Power));
        }
        return best;
    }

    // ---- every frame ----

    public static void Frame(float dt, float t)
    {
        for (int i = Cells.Count - 1; i >= 0; i--)
            if (t > Cells[i].Born + Cells[i].Life + 2f) { Drop(Cells[i]); Cells.RemoveAt(i); }
        bool looks = Plugin.Clouds.Value;
        DarkHere = Mathf.MoveTowards(DarkHere, looks || Plugin.Rain.Value ? DarkAt(View.Focus, t) : 0f, dt * 0.12f);
        RainHere = Mathf.MoveTowards(RainHere, Plugin.Rain.Value ? RainAt(View.Focus, t) : 0f, dt * 0.25f);
        _shafts = 0;
        Find();
        var cam = View.Cam;
        float camY = cam != null ? ((Vector3)cam.transform.position).y : 50f;
        foreach (var c in Cells)
        {
            if (t < c.Born) continue;
            float age = c.Age(t);
            var centre = c.Centre(t);
            // Lightning at its planned moments.
            while (c.Next < c.Strikes.Count && c.Strikes[c.Next].Age <= age)
            {
                var off = c.Strikes[c.Next++].Off;
                if (Plugin.Lightning.Value && age < c.Life) Storm.StrikeAt(InView(centre, off, c.Radius));
            }
            float grown = c.Grown(t);
            // Flashes inside the cloud between the strikes.
            if (c.Thunder && grown > 0.55f && t > c.NextFlash && Plugin.Lightning.Value)
            {
                c.NextFlash = t + 1.5f + Rnd * 6f;
                c.Flash = 1f;
                Sheet(centre + new Vector3((Rnd - 0.5f) * c.Radius, 0f, (Rnd - 0.5f) * c.Radius), 0.5f + 0.5f * c.Power);
            }
            c.Flash = Mathf.Max(0f, c.Flash - dt * 5f);
            if (c.TwisterAge >= 0f && !c.TwisterDone && age >= c.TwisterAge && Plugin.Twisters.Value)
            {
                c.TwisterDone = true;
                Twister.Begin(c, centre + c.TwisterOff, Mathf.Clamp(c.Life * 0.82f - age, 20f, 60f));
            }
            Plugin.Try("thunderhead", () => Cloud(c, t, centre, grown, camY));
            Plugin.Try("rain shaft", () => Shaft(c, t, centre));
        }
        SheetFrame(dt);
        Whitecaps(dt, t);
        Plugin.Try("storm sea", () => SeaFrame(dt, t));
    }

    // Where a strike comes down: if the storm reaches over what is on the screen, somewhere there (the same planned
    // moment, the spot moved into view, so the lightning is seen); otherwise where it was planned.
    static Vector3 InView(Vector3 centre, Vector3 off, float radius)
    {
        var f = View.Focus;
        float half = Mathf.Clamp(View.Height * 0.55f, 6f, 35f);
        var d = f - centre; d.y = 0f;
        if (d.magnitude > radius * 0.75f + half) return centre + off;
        // Pick inside both the storm (0.7 of its radius) and the view, near the planned offset's direction.
        for (int i = 0; i < 8; i++)
        {
            var p = f + new Vector3((Rnd * 2f - 1f) * half * 0.8f, 0f, (Rnd * 2f - 1f) * half * 0.6f);
            var q = p - centre; q.y = 0f;
            if (q.magnitude <= radius * 0.7f) return p;
        }
        var toward = d.magnitude > 0.01f ? d.normalized : Vector3.forward;
        return centre + toward * Mathf.Min(d.magnitude, radius * 0.7f);
    }

    static bool Find()
    {
        if (_puffMesh != null && _cloudSrc != null) return true;
        if (Time.unscaledTime < _nextFind) return false;
        _nextFind = Time.unscaledTime + 3f;
        var clouds = Object.FindObjectOfType<Clouds>();
        if (clouds != null) { _puffMesh = clouds.cloudMesh; _cloudSrc = clouds.material; }
        foreach (var r in Object.FindObjectsOfType<MeshRenderer>())
        {
            var m = r.sharedMaterial;
            if (m != null && m.shader != null && m.shader.name.Contains("Water") && r.name == "water") { _waterSrc = m; _water = r.transform; break; }
        }
        return _puffMesh != null && _cloudSrc != null;
    }

    // ---- the cloud ----

    // The game hides its clouds as the camera comes down to them; so do these.
    public static float Fade(float camY, float y) => Mathf.Pow(Mathf.Clamp01((camY - y - 2f) / 18f), 0.5f);
    public static Mesh PuffMesh => _puffMesh;

    // The storm's own copy of the game's cloud material: darker, and able to light up from inside.
    public static Material CloudMaterial(Cell c)
    {
        if (c.CloudMat != null) return c.CloudMat;
        if (_cloudSrc == null) return null;
        c.CloudMat = new Material(_cloudSrc) { name = "dice-weather-thunderhead" };
        c.CloudMat.hideFlags = HideFlags.HideAndDontSave;
        var tint = Overcast.OrigTint ?? (_cloudSrc.HasProperty(ColorTint) ? _cloudSrc.GetColor(ColorTint) : Color.white);
        // Seen from above, where the sun lights it: a storm's top is pale grey, a shower's nearly white.
        float grey = c.Thunder ? 0.66f + 0.08f * (c.Id * 0.618f % 1f) : 0.82f + 0.08f * (c.Id * 0.618f % 1f);
        c.CloudMat.SetColor(ColorTint, new Color(tint.r * grey, tint.g * grey * 1.03f, tint.b * grey * 1.12f, tint.a));
        if (c.CloudMat.HasProperty(EmissionPalette))
        {
            c.CloudMat.SetTexture(EmissionPalette, Bits.White());
            c.CloudMat.SetColor(EmissionTint, new Color(0.72f, 0.8f, 1f));
            c.CloudMat.SetFloat(EmissionFactor, 0f);
        }
        return c.CloudMat;
    }

    static void MakeCloud(Cell c)
    {
        var rng = new System.Random(unchecked(c.Id * 7919 + Sky.Seed));
        float U() => (float)rng.NextDouble();
        c.Cloud = new GameObject("dice-weather-thunderhead");
        Object.DontDestroyOnLoad(c.Cloud);
        CloudMaterial(c);
        float rad = c.Radius;
        var down = c.Vel.sqrMagnitude > 0.0001f ? c.Vel.normalized : Vector3.right;
        int n = c.Thunder ? 40 : 20;
        for (int i = 0; i < n; i++)
        {
            float k = i / (float)n, a = U() * Mathf.PI * 2f;
            Vector3 local, scale;
            float order;
            if (k < 0.5f)
            {
                // The base.
                float d = Mathf.Sqrt(U()) * rad * 0.6f, s = 3.5f + 2.5f * U();
                local = new Vector3(Mathf.Cos(a) * d, CloudBase + U() * 2f, Mathf.Sin(a) * d);
                scale = new Vector3(s, s * 0.7f, s);
                order = d / rad * 0.4f;
            }
            else if (k < 0.78f && c.Thunder)
            {
                // The tower.
                float d = Mathf.Sqrt(U()) * rad * 0.3f, s = 4f + 2.5f * U();
                local = new Vector3(Mathf.Cos(a) * d, CloudBase + 2f + U() * 6f, Mathf.Sin(a) * d);
                scale = new Vector3(s, s * 0.9f, s);
                order = 0.45f;
            }
            else
            {
                // The anvil, spreading downwind (a shower only has a lumpy top).
                float d = Mathf.Sqrt(U()) * rad * (c.Thunder ? 0.7f : 0.45f), s = 3.5f + 2f * U();
                local = new Vector3(Mathf.Cos(a) * d, CloudBase + (c.Thunder ? 8f + U() * 2f : 2f + U() * 2f), Mathf.Sin(a) * d) + (c.Thunder ? down * (rad * 0.25f) : Vector3.zero);
                scale = c.Thunder ? new Vector3(s * 1.3f, s * 0.45f, s * 1.3f) : new Vector3(s, s * 0.8f, s);
                order = c.Thunder ? 0.8f : 0.5f;
            }
            var go = new GameObject("puff");
            go.transform.SetParent(c.Cloud.transform, false);
            go.transform.localPosition = local;
            go.transform.localRotation = Quaternion.AngleAxis(U() * 360f, Vector3.up);
            go.transform.localScale = Vector3.zero;
            go.AddComponent<MeshFilter>().sharedMesh = _puffMesh;
            var mr = go.AddComponent<MeshRenderer>();
            mr.sharedMaterial = c.CloudMat;
            mr.shadowCastingMode = ShadowCastingMode.Off;
            c.Puffs.Add((go.transform, scale, order, U() * 6.28f));
        }
    }

    static void Cloud(Cell c, float t, Vector3 centre, float grown, float camY)
    {
        if (!Plugin.Clouds.Value || _puffMesh == null || grown <= 0.001f || camY < CloudBase + 4f)
        {
            if (c.Cloud != null && c.Cloud.activeSelf) c.Cloud.SetActive(false);
            return;
        }
        if (c.Cloud == null) MakeCloud(c);
        if (!c.Cloud.activeSelf) c.Cloud.SetActive(true);
        c.Cloud.transform.position = new Vector3(centre.x, 0f, centre.z);
        foreach (var (tr, scale, order, phase) in c.Puffs)
        {
            float g = Mathf.Clamp01((grown - order * 0.35f) / 0.65f);
            g = g * g * (3f - 2f * g);
            var lp = (Vector3)tr.localPosition;
            float s = g * Fade(camY, lp.y + scale.y * 0.5f) * (1f + 0.05f * Mathf.Sin(t * 0.35f + phase));
            tr.localScale = scale * s;
        }
        if (c.CloudMat != null && c.CloudMat.HasProperty(EmissionFactor))
        {
            float f = c.Flash > 0f ? c.Flash * (0.6f + 0.4f * Mathf.Sin(t * 60f)) * 3f : 0f;
            c.CloudMat.SetFloat(EmissionFactor, f);
        }
    }

    // ---- the curtain of rain ----

    static void Shaft(Cell c, float t, Vector3 centre)
    {
        float r = c.Raining(t) * (0.5f + 0.5f * c.Power);
        if (!Plugin.Rain.Value || r <= 0.01f || Sky.Winter)
        {
            if (c.Shaft != null && c.Shaft.gameObject.activeSelf) c.Shaft.gameObject.SetActive(false);
            return;
        }
        _shafts++;
        if (c.Shaft == null)
        {
            var go = new GameObject("dice-weather-rain-shaft");
            go.SetActive(false);
            Object.DontDestroyOnLoad(go);
            c.Shaft = go.AddComponent<LocalVolumetricFog>();
            var p0 = c.Shaft.parameters;
            p0.albedo = new Color(0.56f, 0.6f, 0.67f);
            p0.volumeMask = null;
            p0.size = new Vector3(c.Radius * 1.5f, CloudBase + 1f, c.Radius * 1.5f);
            p0.positiveFade = new Vector3(0.4f, 0.06f, 0.4f);
            p0.negativeFade = new Vector3(0.4f, 0.03f, 0.4f);
            p0.invertFade = false;
            p0.distanceFadeStart = 9000f;
            p0.distanceFadeEnd = 10000f;
            p0.meanFreePath = 9999f;
            c.Shaft.parameters = p0;
        }
        if (!Haze.VolumetricsOn) return;
        var go2 = c.Shaft.gameObject;
        go2.transform.position = new Vector3(centre.x, (CloudBase + 1f) * 0.5f - 0.5f, centre.z);
        var p = c.Shaft.parameters;
        p.meanFreePath = 1f / Mathf.Lerp(1f / 600f, 1f / 28f, r);
        c.Shaft.parameters = p;
        if (!go2.activeSelf) go2.SetActive(true);
    }

    // ---- rough sea while a storm is near ----

    // The game's sea is one piece, so the storm's wind roughens all of it in view as a storm comes near: higher,
    // quicker, choppier waves, a little more foam and a darker colour, easing in and out. Right under the storm there are
    // white horses besides (Whitecaps) and the curtain of rain.
    static float _seaK, _seaApplied = -1f;
    static bool _seaSaved;
    static float _amp0, _scale0, _time0, _foam0, _foamTime0, _foamScale0;
    static bool _seaFine;
    public static Material WaterMat => _waterSrc;
    static Color _shallow0, _deep0;

    static void SeaFrame(float dt, float t)
    {
        float want = 0f;
        if (Plugin.StormSea.Value)
            foreach (var c in Cells)
            {
                float g = c.Grown(t) * c.Power * (c.Thunder ? 1f : 0.45f);
                if (g <= 0f) continue;
                float d = (c.Centre(t) - View.Focus).magnitude;
                want = Mathf.Max(want, g * (1f - Smooth(c.Radius * 0.6f, c.Radius + View.Wide * 0.5f, d)));
            }
        _seaK = Mathf.MoveTowards(_seaK, want, dt * 0.08f);
        if (_waterSrc == null || Mathf.Abs(_seaK - _seaApplied) < 0.01f) return;
        if (!_seaSaved)
        {
            _amp0 = _waterSrc.GetFloat("_DisplacementAmplitude"); _scale0 = _waterSrc.GetFloat("_DisplacementScale");
            _time0 = _waterSrc.GetFloat("_DisplacementTimeScale"); _foam0 = _waterSrc.GetFloat("_SeaFoamThreshold");
            _foamTime0 = _waterSrc.GetFloat("_SeaFoamTimeScale");
            _foamScale0 = _waterSrc.GetFloat("_SeaFoamScale");
            _shallow0 = _waterSrc.GetColor("_ShallowColor"); _deep0 = _waterSrc.GetColor("_DeepColor");
            _seaSaved = true;
        }
        _seaApplied = _seaK;
        float k = _seaK;
        var m = _waterSrc;
        // Only what changes smoothly: the height of the waves, the amount of foam, the colour. The shader's speeds and
        // sizes multiply the time and the position, so the least change of one throws the whole sea into another
        // phase at once (the sea jumps); those stay as the game has them.
        m.SetFloat("_DisplacementAmplitude", _amp0 + SeaAmp * k);
        m.SetFloat("_SeaFoamThreshold", _foam0 + FoamThr * k);
        // Finer foam under a storm (the game's comes in big round blobs that would read as pebbles): switched once,
        // while there is next to no foam to see jump.
        bool fine = _seaFine ? k > 0.02f : k > 0.035f;
        if (fine != _seaFine) { _seaFine = fine; m.SetFloat("_SeaFoamScale", _foamScale0 * (fine ? 1f + FoamScale : 1f)); }
        var dark = new Color(0.12f, 0.36f, 0.5f, 1f);
        m.SetColor("_ShallowColor", Color.Lerp(_shallow0, dark, SeaDark * k));
        m.SetColor("_DeepColor", Color.Lerp(_deep0, dark, SeaDark * 1.1f * k));
        if (k <= 0.001f) SeaRestore();
    }

    static void SeaRestore()
    {
        if (!_seaSaved || _waterSrc == null) { _seaSaved = false; return; }
        var m = _waterSrc;
        m.SetFloat("_DisplacementAmplitude", _amp0); m.SetFloat("_DisplacementScale", _scale0);
        m.SetFloat("_DisplacementTimeScale", _time0); m.SetFloat("_SeaFoamThreshold", _foam0);
        m.SetFloat("_SeaFoamTimeScale", _foamTime0);
        m.SetFloat("_SeaFoamScale", _foamScale0);
        _seaFine = false;
        m.SetColor("_ShallowColor", _shallow0); m.SetColor("_DeepColor", _deep0);
        _seaSaved = false;
        _seaApplied = -1f;
    }

    static bool NearLand(Vector3 p)
    {
        if (Ground.Height(p, out _, out _)) return true;
        for (int i = 0; i < 8; i++)
        {
            float a = i * Mathf.PI / 4f;
            if (Ground.Height(p + new Vector3(Mathf.Cos(a) * 1.6f, 0f, Mathf.Sin(a) * 1.6f), out _, out _)) return true;
        }
        return false;
    }

    static float _capCarry;

    // White horses: bursts of spray on the rough sea in view.
    static void Whitecaps(float dt, float t)
    {
        if (!Plugin.StormSea.Value) return;
        float best = 0f;
        Cell near = null;
        foreach (var c in Cells)
        {
            float k = c.Grown(t) * c.Power * (c.Thunder ? 1f : 0.4f);
            if (k > best && (c.Centre(t) - View.Focus).magnitude < c.Radius + View.Wide * 0.7f) { best = k; near = c; }
        }
        if (near == null || best < 0.25f) return;
        _capCarry += best * 40f * dt;
        int n = (int)_capCarry;
        _capCarry -= n;
        float half = Mathf.Clamp(View.Height * 0.8f, 10f, 40f);
        for (int i = 0; i < n; i++)
        {
            var at = View.Focus + new Vector3((Rnd * 2f - 1f) * half, 0f, (Rnd * 2f - 1f) * half);
            var o = near.Centre(t);
            if ((at - o).magnitude > near.Radius * 0.85f || NearLand(at)) continue;
            var wind = Wind.At(at, t) * 2.5f + Wind.Dir * (1.5f * best);
            // A crest breaking: a short burst of fine white spray blown downwind.
            for (int s = 0; s < 6; s++)
                Bits.Spray(new Vector3(at.x + (Rnd - 0.5f) * 0.5f, Ground.WaterLevel + 0.04f, at.z + (Rnd - 0.5f) * 0.5f),
                    wind + new Vector3((Rnd - 0.5f) * 0.8f, 0.5f + Rnd * 0.9f, (Rnd - 0.5f) * 0.8f), 0.018f + Rnd * 0.02f, 0.35f + Rnd * 0.35f);
        }
    }

    // ---- sheet lightning: the cloud lights up from inside ----

    static void Sheet(Vector3 at, float power)
    {
        if (_sheetGo == null)
        {
            _sheetGo = new GameObject("dice-weather-sheet-lightning");
            Object.DontDestroyOnLoad(_sheetGo);
            _sheetHd = _sheetGo.AddHDLight(HDLightTypeAndShape.Point);
            _sheet = _sheetGo.GetComponent<Light>();
            _sheetHd.color = new Color(0.78f, 0.84f, 1f);
            _sheetHd.range = 90f;
            _sheetHd.intensity = 0f;
            _sheet.enabled = false;
        }
        _sheetGo.transform.position = new Vector3(at.x, CloudBase - 8f, at.z);
        _sheetLevel = power;
    }

    static void SheetFrame(float dt)
    {
        if (_sheetHd == null) return;
        _sheetLevel = Mathf.Max(0f, _sheetLevel - dt * 4f);
        float flicker = _sheetLevel > 0f ? (0.55f + 0.45f * Mathf.Sin(Time.time * 53f)) : 0f;
        _sheetHd.intensity = _sheetLevel * flicker * Storm.FlashLumens * 6f;
        bool on = _sheetLevel > 0.01f;
        if (_sheet.enabled != on) _sheet.enabled = on;
    }

    // ---- tidying ----

    static void Drop(Cell c)
    {
        if (c.Cloud != null) Object.Destroy(c.Cloud);
        if (c.CloudMat != null) Object.Destroy(c.CloudMat);
        if (c.Shaft != null) Object.Destroy(c.Shaft.gameObject);
        c.Cloud = null; c.Shaft = null;
    }

    public static void Clear()
    {
        foreach (var c in Cells) Drop(c);
        Cells.Clear();
        SeaRestore();
        _seaK = 0f;
        DarkHere = RainHere = 0f;
        _shafts = 0;
        if (_sheetGo != null) Object.Destroy(_sheetGo);
        _sheetGo = null; _sheet = null; _sheetHd = null;
    }

    public static string Describe(float t)
    {
        var sb = new System.Text.StringBuilder($"storms {Cells.Count}, dark {DarkHere:0.00}, rain {RainHere:0.00}:");
        foreach (var c in Cells)
        {
            var o = c.Centre(t);
            sb.Append($" [{(c.Thunder ? "thunder" : "shower")} age {c.Age(t):0}/{c.Life:0} at {o.x:0},{o.z:0} r {c.Radius:0} grown {c.Grown(t):0.00} rain {c.Raining(t):0.00} strikes {c.Next}/{c.Strikes.Count}]");
        }
        return sb.ToString();
    }
}
