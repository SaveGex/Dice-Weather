using DiceKingdoms.Environment;
using UnityEngine;

namespace Weather;

// The game's own clouds and cloudiness, made heavier for bad weather: more of the sky covered, the clouds darker, and
// the game's cloudiness dimming the sun under rain and storms. They drift with the round's wind, as the storms do.
internal static class Overcast
{
    static Clouds _clouds;
    static DayNightCycle _cycle;
    static Clouds.Parameters _orig;
    static Color _origTint = Color.white;
    static float _origCloudiness, _nextFind, _level;
    static bool _have;
    // The game's own cloud colour, before any storm darkened it (storm clouds start from it).
    public static Color? OrigTint => _have ? _origTint : null;
    static readonly int Tint = Shader.PropertyToID("_ColorTint");

    static bool Find()
    {
        if (_clouds != null && _cycle != null) return true;
        if (Time.unscaledTime < _nextFind) return false;
        _nextFind = Time.unscaledTime + 2f;
        _clouds = Object.FindObjectOfType<Clouds>();
        _cycle = Object.FindObjectOfType<DayNightCycle>();
        if (_clouds == null || _cycle == null) return false;
        _orig = _clouds.parameters;
        _origTint = _clouds.material != null ? _clouds.material.GetColor(Tint) : Color.white;
        _origCloudiness = _cycle.targetCloudiness;
        _have = true;
        return true;
    }

    public static void Frame(float dt, float t)
    {
        float want = Plugin.Clouds.Value ? Sky.CloudLevel : 0f;
        _level = Mathf.MoveTowards(_level, want, dt * 0.05f);
        // From above the clouds (the camera far out) fair-weather clouds would hide the map: fewer of them there.
        float camY = View.Cam != null ? ((Vector3)View.Cam.transform.position).y : 40f;
        float fairWant = Sun.Fair * Mathf.Lerp(1f, 0.3f, Mathf.SmoothStep(0f, 1f, (camY - 55f) / 35f));
        _fair = Sun.TestFair >= 0f ? fairWant : Mathf.MoveTowards(_fair, fairWant, dt * 0.05f);
        // Fair-weather clouds on a clear day: some way toward a cloudy sky's cover, but not its colour or wind.
        float cover = Mathf.Max(_level, _fair * FairDepth);
        // The clouds' drift: the round's wind, eased from one round's to the next.
        var target = TestVel ?? Sky.Drift * SteerSpeed;
        if (TestVel.HasValue) Steering = target;
        if (Steering.sqrMagnitude < 1e-8f) Steering = target;
        var gap = target - Steering;
        float step = dt * 0.02f, len = gap.magnitude;
        Steering = len <= step ? target : Steering + gap * (step / len);
        bool steer = Steer && Plugin.Clouds.Value;
        if (cover <= 0.001f && !_have && !steer) return;
        if (!Find()) return;
        var p = _clouds.parameters;
        p.maskThreshold = Mathf.Min(Mathf.Lerp(_orig.maskThreshold, 0.22f, _level), Mathf.Lerp(_orig.maskThreshold, FairThreshold, _fair));
        p.maskTransition = Mathf.Lerp(_orig.maskTransition, 0.45f, cover);
        if (TestDeform >= 0f) p.deformSpeed = TestDeform; else p.deformSpeed = _orig.deformSpeed;
        p.windSpeed = steer ? SteerWind(t) : OldWind ? _orig.windSpeed * (1f + _level * 1.5f) : _orig.windSpeed;
        // The game's own clouds keep their shadows off, as the game has them: it places its clouds round the camera, so
        // from far out their shadows land well away from where the clouds are seen. (Nearer in, Sun casts the shadows
        // of fair-weather clouds itself.)
        p.castShadows = _orig.castShadows;
        _clouds.parameters = p;
        float dark = Mathf.Clamp01(Sky.StormLevel * 0.5f + Sky.RainLevel * 0.25f);
        if (_clouds.material != null) _clouds.material.SetColor(Tint, Color.Lerp(_origTint, new Color(0.45f, 0.48f, 0.55f, _origTint.a), dark));
        // Only rain and storms dim the sun; on a cloudy day it shines through the gaps and the clouds' shadows drift
        // over the islands.
        _cycle.targetCloudiness = Mathf.Max(_origCloudiness, Mathf.Clamp01(Sky.StormLevel * 0.85f + Sky.RainLevel * 0.45f));
        if (cover <= 0.001f && !steer) Restore();
    }

    // All clouds drift with one wind, as clouds at one height do: the game's own, the storms (Thunder plans them along
    // the round's wind at about this pace) and the shadows of fair-weather clouds (Sun). A storm's gusts are wind at the
    // ground; they do not hurry the clouds.
    // The game draws its clouds shifted by minus the time (Time.time) times their windSpeed (so they drift against it,
    // x along x, y along z), and a windSpeed changed on the way sends every cloud leaping across the sky: raised under a
    // storm, 1.5 times its darkness, it sent them racing at ten to fifty times their pace while the storm came on (the
    // later in the match, the faster), and back when it left. The drift is kept here instead, at the steering wind's
    // pace and in its direction, and windSpeed set to minus that place over the time.
    public static bool Steer = true, OldWind;
    public static float SteerSpeed = 0.4f, TestDeform = -1f;
    public static Vector3? TestVel;
    public static Vector3 Steering = Vector3.zero;
    static Vector2 _at;      // how far the game's clouds have drifted (world x, z)
    static int Resets;
    static float _atTime = -1f;

    static Unity.Mathematics.float2 SteerWind(float t)
    {
        if (_atTime < 0f || t < _atTime) { _at = new Vector2(_orig.windSpeed.x, _orig.windSpeed.y) * -t; _atTime = t; Resets++; }   // where they are now
        _at += new Vector2(Steering.x, Steering.z) * (t - _atTime);
        _atTime = t;
        if (t < 1f) return _orig.windSpeed;
        return new Unity.Mathematics.float2(-_at.x / t, -_at.y / t);
    }

    // Test: where the game's clouds are (to measure how fast they drift).
    public static string Probe()
    {
        if (!Find()) return "clouds: none";
        var p = _clouds.parameters;
        float el = float.NaN;
        try
        {
            var pi = typeof(Clouds).GetProperty("Elapsed", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
            if (pi != null) el = (float)pi.GetValue(null);
        }
        catch (System.Exception) { }
        var sb = new System.Text.StringBuilder();
        var cam = View.Cam;
        if (cam != null) { var ct = cam.transform; sb.Append($"camera {(Vector3)ct.position} fwd {(Vector3)ct.forward} up {(Vector3)ct.up} fov {cam.fieldOfView:0.0} aspect {cam.aspect:0.000}; "); }
        foreach (var c in Thunder.Cells) sb.Append($"storm {c.Id} moving {c.Vel.x:0.000},{c.Vel.z:0.000} ({c.Vel.magnitude:0.00}); ");
        sb.Append($"clouds: resets {Resets} at {_at.x:0.0},{_at.y:0.0} steer {Steering.x:0.000},{Steering.z:0.000} level {_level:0.00} elapsed {el:0.00} time {Time.time:0.00} wind {p.windSpeed.x:0.000},{p.windSpeed.y:0.000} (game {_orig.windSpeed.x:0.000},{_orig.windSpeed.y:0.000}) split {p.windSpeedSplit} deform {p.deformSpeed}");
        return sb.ToString();
    }

    static float _fair;
    public static float FairDepth = 1f, FairThreshold = 0.14f;

    public static void Restore()
    {
        _level = 0f;
        _fair = 0f;
        if (!_have) return;
        if (_clouds != null)
        {
            _clouds.parameters = _orig;
            if (_clouds.material != null) _clouds.material.SetColor(Tint, _origTint);
        }
        if (_cycle != null) _cycle.targetCloudiness = _origCloudiness;
        _atTime = -1f;
        _have = false;
        _clouds = null;
    }
}
