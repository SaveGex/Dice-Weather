using System;
using DiceKingdoms.Environment;
using DiceKingdoms.Interface;
using DiceModders.ModCore;
using UnityEngine;

namespace Weather;

// Day and night through the game's own day/night cycle (its sun, sky and night look): the clock follows the round.
// The harvest begins in the morning, the disasters at midday, building in the afternoon and on into golden hour,
// combat in the evening as night falls; the next harvest brings the dawn. The clock only ever runs forward, so night
// turns into morning through the sunrise, never back through the evening. The hours come from the config. While the
// dice of the harvest fill the screen, or the game swings the camera to the disasters, the clock waits, and so does
// the phase's own course: when the picture is yours again the phase picks up from where it stood (after the dice, the
// sunrise and the morning), so the changes are seen, not missed behind the interface. A match opens at sunrise.
internal static class Day
{
    public static float ForcedHour = -1f;
    public static float Hour { get; private set; } = 9f;
    static DayNightCycle _cycle;
    static float _clock = -1f;          // hours, always growing
    static float _gameTime, _gameTarget;
    static bool _driving;
    static float _nextFind, _nextHarvestLook;
    static float _phaseSeen, _phaseMark = -1f;     // how long the current phase has been in view (not behind menus)
    static HarvestInterface _harvest;
    public static bool Busy { get; private set; }
    public static float NightLevel { get; private set; }

    static DayNightCycle Cycle()
    {
        if (_cycle != null) return _cycle;
        if (Time.unscaledTime < _nextFind) return null;
        _nextFind = Time.unscaledTime + 2f;
        _cycle = UnityEngine.Object.FindObjectOfType<DayNightCycle>();
        return _cycle;
    }

    // The hour the round wants now.
    static float Wanted(float age)
    {
        float harvest = Plugin.HarvestHour.Value, disasters = Plugin.DisastersHour.Value, build = Plugin.BuildHour.Value, combat = Plugin.CombatHour.Value;
        static float Toward(float from, float to, float age, float seconds) => Mathf.Lerp(from, to, Mathf.Clamp01(age / seconds));
        return Sky.Phase switch
        {
            MatchPhase.Start => Toward(harvest - 1.5f, harvest, age, 10f),
            MatchPhase.Harvest => Toward(harvest, disasters - 1f, age, 45f),
            MatchPhase.Disasters => Toward(disasters, build - 0.5f, age, 35f),
            MatchPhase.Build => Toward(build, Mathf.Max(build, 18.2f), age, 110f),
            MatchPhase.Combat => Toward(combat, combat + 3.5f, age, 50f),
            _ => Hour,
        };
    }

    public static void Frame(float dt, float t)
    {
        bool on = Plugin.DayNight.Value || ForcedHour >= 0f;
        var cycle = Cycle();
        if (cycle == null) return;
        if (!on) { if (_driving) Restore(); return; }
        if (!_driving)
        {
            _gameTime = cycle.timeOfDay; _gameTarget = cycle.targetTimeOfDay;
            _driving = true;
        }
        if (Sky.PhaseStart != _phaseMark) { _phaseMark = Sky.PhaseStart; _phaseSeen = 0f; }
        Busy = ForcedHour < 0f && IsBusy(t);
        if (!Busy) _phaseSeen += dt;
        if (_clock < 0f)
        {
            // A match just begun, or the weather just turned back on: straight to the round's hour. Running there from
            // the game's own clock (midday) went round through the evening and the night in the first seconds.
            _clock = ForcedHour >= 0f ? ForcedHour : Wanted(_phaseSeen);
        }
        float want = ForcedHour >= 0f ? ForcedHour : Busy ? _clock % 24f : Wanted(_phaseSeen);
        // Forward only: the wanted hour on the clock's current day or the next.
        float day = Mathf.Floor(_clock / 24f) * 24f;
        float next = day + want;
        if (next < _clock - 0.05f) next += 24f;
        float gap = next - _clock;
        // Small gaps ease; a long way round runs quickly through the dead of night (nothing changes there), slowly
        // through the sunrise and the sunset (to be seen), and at 1.5 hours a second over the day.
        float h0 = _clock % 24f;
        float cap = h0 >= 20.2f || h0 < 4.6f ? 5f : (h0 >= 4.6f && h0 < 8f) || (h0 >= 16.8f && h0 < 20.2f) ? 0.8f : 1.5f;
        _clock += Mathf.Min(gap, Mathf.Clamp(gap * 0.6f, 0.08f, cap) * dt);
        if (_clock > 1000f) _clock -= 960f;
        Hour = _clock % 24f;
        NightLevel = 1f - Mathf.Clamp01((Hour - 5.2f) / 1.6f) * Mathf.Clamp01((19.6f - Hour) / 1.6f);
        float tod = ToCycle(Hour);
        cycle.timeOfDay = tod;
        cycle.targetTimeOfDay = tod;
    }

    // The dice of the harvest are on the screen, or the disasters have the camera.
    static bool IsBusy(float t)
    {
        if (Sky.Phase == MatchPhase.Disasters) return true;
        if (Sky.Phase != MatchPhase.Harvest) return false;
        if (_harvest == null || t > _nextHarvestLook)
        {
            _nextHarvestLook = t + 1f;
            _harvest = UnityEngine.Object.FindObjectOfType<HarvestInterface>();
        }
        return _harvest != null && _harvest.isActiveAndEnabled && _harvest.dicesHolder != null && _harvest.dicesHolder.gameObject.activeInHierarchy;
    }

    // The game's own night is only the sun going out under a bright sky, so the picture is toned here as well: warm at
    // dawn and in golden hour, darker and bluer at night (still light enough to play). Gain per channel, and an offset.
    public static bool Toning => _driving;
    public static Vector4 Tone()
    {
        if (!_driving) return new Vector4(1f, 1f, 1f, 0f);
        float h = Hour;
        float night = 1f - Mathf.Clamp01((h - 5.2f) / 1.6f) * Mathf.Clamp01((19.6f - h) / 1.6f);
        float golden = Mathf.Clamp01(1f - Mathf.Abs(h - 18.1f) / 1.6f);
        float dawn = Mathf.Clamp01(1f - Mathf.Abs(h - 6.4f) / 1.3f);
        return new Vector4(
            1f + 0.12f * golden + 0.06f * dawn - 0.22f * night,
            1f + 0.02f * golden - 0.02f * dawn - 0.10f * night,
            1f - 0.06f * golden + 0.03f * dawn + 0.12f * night,
            -0.42f * night - 0.04f * golden);
    }

    // The game's cycle: 0 sunrise (6:00), 0.25 noon, 0.5 sunset (18:00), 0.75 midnight.
    static float ToCycle(float hour) { float x = (hour - 6f) / 24f; return x - Mathf.Floor(x); }
    static float ToHours(float tod) => (tod * 24f + 6f) % 24f;

    public static void Restore()
    {
        if (!_driving) return;
        _driving = false;
        _clock = -1f;
        NightLevel = 0f;
        if (_cycle == null) return;
        _cycle.targetTimeOfDay = _gameTarget;
        _cycle.timeOfDay = _gameTime;
    }
}
