using DiceKingdoms.Environment;
using UnityEngine;

namespace Weather;

// The game's own clouds and cloudiness, made heavier for bad weather: more of the sky covered, the clouds darker, and
// the game's cloudiness dimming the sun under rain and storms.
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
        if (cover <= 0.001f && !_have) return;
        if (!Find()) return;
        var p = _clouds.parameters;
        p.maskThreshold = Mathf.Min(Mathf.Lerp(_orig.maskThreshold, 0.22f, _level), Mathf.Lerp(_orig.maskThreshold, FairThreshold, _fair));
        p.maskTransition = Mathf.Lerp(_orig.maskTransition, 0.45f, cover);
        p.windSpeed = _orig.windSpeed * (1f + _level * 1.5f);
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
        if (cover <= 0.001f) Restore();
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
        _have = false;
        _clouds = null;
    }
}
