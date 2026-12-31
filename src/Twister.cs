using System;
using DiceKingdoms.Interface;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Weather;

// Now and then a storm drops a tornado onto the land or a waterspout onto the sea: the game's own tornado (its funnel,
// debris and smoke), silent so that nobody takes it for the disaster, with a skirt of dust or spray where it touches
// down and, over the sea, a pale funnel. It wanders downwind for half a minute or so and thins away. Nothing is harmed.
internal static class Twister
{
    public static bool Active { get; private set; }
    public static Vector3 Base { get; private set; }
    public static float Top { get; private set; } = 9f;
    public static float Width { get; private set; } = 1f;
    static bool _sea, _planned, _done;
    static float _when, _start, _life = 35f, _carry, _skirt;
    static Vector3 _from, _vel;
    static readonly System.Random R = new();
    static GameObject _visual;
    static TornadoVisual _tv;
    static MaterialPropertyBlock _pale;
    public static string Info = "";

    static void MakeVisual()
    {
        DropVisual();
        TornadoVisual prefab = null;
        foreach (var t in Resources.FindObjectsOfTypeAll<TornadoVisual>()) if (!t.gameObject.scene.IsValid()) { prefab = t; break; }
        if (prefab == null) { Info = "no tornado prefab"; return; }
        _visual = Object.Instantiate(prefab.gameObject);
        _visual.name = "dice-weather-twister";
        Object.DontDestroyOnLoad(_visual);
        _visual.transform.position = Base;
        // Silent: it is weather, not the disaster.
        foreach (var a in _visual.GetComponentsInChildren<AudioSource>(true)) { a.mute = true; a.enabled = false; }
        _tv = _visual.GetComponent<TornadoVisual>();
        _visual.SetActive(true);
        if (_tv != null)
        {
            _tv.startTime = Time.time;
            _tv.duration = _life;
            _tv.dying = false;
        }
        if (_sea)
        {
            // A waterspout: the funnel pale, like spray.
            _pale ??= new MaterialPropertyBlock();
            _pale.Clear();
            _pale.SetTexture(Shader.PropertyToID("_ColorPalette"), Bits.White());
            _pale.SetColor(Shader.PropertyToID("_ColorTint"), new Color(0.74f, 0.86f, 1f, 1f));
            foreach (var r in _visual.GetComponentsInChildren<MeshRenderer>(true)) r.SetPropertyBlock(_pale);
            // Its earthy debris is left out: over the sea our spray climbs it instead.
            var debris = _visual.transform.Find("Rotating Debris");
            if (debris != null) debris.gameObject.SetActive(false);
        }
        Info = $"game tornado, duration {_tv?.duration}, speed {_tv?.tornadoSpeed}, scale times {_tv?.scaleDurationHorizontal}/{_tv?.scaleDurationVertical}";
    }

    static void DropVisual()
    {
        if (_visual != null) Object.Destroy(_visual);
        _visual = null; _tv = null;
    }
    static float Rnd => (float)R.NextDouble();

    // Decided with the round's weather: a quarter of strong storms bring one, at a set time and place.
    public static void Plan(int round, bool storm, System.Random rng)
    {
        _planned = false; _done = false;
        if (!storm) return;
        if (rng.NextDouble() > 0.3) return;
        _planned = true;
        _when = 60f + (float)rng.NextDouble() * 90f;
        float a = (float)rng.NextDouble() * Mathf.PI * 2f, d = (float)rng.NextDouble() * Sky.CellRadius * 0.6f;
        _from = new Vector3(Mathf.Cos(a) * d, 0f, Mathf.Sin(a) * d);   // from the storm cell's centre
    }

    public static void Test(Vector3 at, bool sea)
    {
        Begin(at, sea);
    }

    static void Begin(Vector3 at, bool sea)
    {
        Ground.Height(at, out float gy, out _);
        _sea = sea || gy <= Ground.WaterLevel + 0.01f;
        Base = new Vector3(at.x, gy, at.z);
        _from = Base;
        var drift = Sky.CellVelocity.sqrMagnitude > 0.001f ? Sky.CellVelocity.normalized : Wind.Dir;
        _vel = drift * (0.5f + Rnd * 0.4f);
        _start = Time.time;
        _life = 30f + Rnd * 15f;
        Top = 8f + Rnd * 4f;
        Active = true;
        try { MakeVisual(); } catch (Exception e) { Info = e.Message; DropVisual(); }
        Plugin.L.LogInfo($"A {(_sea ? "waterspout" : "tornado")} at {Base.x:0},{Base.z:0} ({Info}).");
    }

    public static void Frame(float dt, float t)
    {
        if (!Plugin.Twisters.Value) { if (Active) Clear(); return; }
        if (!Active && _planned && !_done && Sky.Kind == Kind.Storm && t - Sky.RoundStart > _when && Sky.StormLevel > 0.5f)
        {
            _done = true;
            Begin(Sky.Cell + _from, false);
        }
        if (!Active) return;
        float age = t - _start;
        if (age > _life + 3f) { Clear(); return; }
        if (age > _life) return;   // the game's tornado shrinks away
        // It wanders: downwind, with a slow weave.
        var weave = new Vector3(-_vel.z, 0f, _vel.x) * Mathf.Sin(age * 0.35f) * 0.6f;
        var p = Base + (_vel + weave) * dt;
        Ground.Height(p, out float gy, out _);
        bool sea = gy <= Ground.WaterLevel + 0.01f;
        Base = new Vector3(p.x, Mathf.Lerp(Base.y, gy, dt * 3f), p.z);
        if (_visual != null) _visual.transform.position = Base;
        // Grows in, holds, thins out.
        float life = Mathf.Clamp01(age / 4f) * Mathf.Clamp01((_life - age) / 5f);
        Width = 0.5f + life * 0.6f;
        if (!View.Visible(Base + Vector3.up * Top * 0.5f, Top)) return;
        // Our own funnel of bits only if the game's tornado could not be had; over the sea a few climbing sprays.
        _carry += life * (_visual == null ? 70f : sea ? 25f : 0f) * dt;
        int n = (int)_carry;
        _carry -= n;
        for (int i = 0; i < n; i++)
        {
            float h = Rnd * Top * 0.2f;
            byte cell = sea ? Cells.White : (R.Next(5) == 0 ? Cells.SummerDark : R.Next(2) == 0 ? Cells.BrownLight : Cells.BrownDark);
            float size = sea ? 0.06f + Rnd * 0.06f : 0.04f + Rnd * 0.05f;
            Bits.Orbit(Rnd * Mathf.PI * 2f, h, 0.35f + Rnd * 1.6f, 5f + Rnd * 4f, 1.6f + Rnd * 2.2f, cell, size);
        }
        // The skirt where it touches down.
        _skirt += life * 30f * dt;
        int k = (int)_skirt;
        _skirt -= k;
        for (int i = 0; i < k; i++)
        {
            float a = Rnd * Mathf.PI * 2f;
            var dir = new Vector3(Mathf.Cos(a), 0f, Mathf.Sin(a));
            var at = Base + dir * (0.3f + Rnd * 0.5f) + Vector3.up * 0.05f;
            var vel = new Vector3(-dir.z, 0f, dir.x) * 3f + dir * 1.5f + Vector3.up * (1f + Rnd * 1.5f);
            if (sea) Bits.Spray(at, vel, 0.05f + Rnd * 0.05f);
            else Bits.Chip(at, vel, R.Next(2) == 0 ? Cells.BrownLight : Cells.BrownDark, 0.03f + Rnd * 0.03f, 1.5f);
        }
    }

    public static void Clear() { Active = false; DropVisual(); }
}
