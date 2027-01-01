using System;
using System.Collections.Generic;
using BepInEx.Unity.IL2CPP;
using DiceModders.ModCore;
using UnityEngine;
using Core = DiceModders.ModCore.ModCore;

namespace Weather;

internal enum Kind { Clear, Cloudy, Fog, Rain, Storm }

// The weather of every round comes from the map and the round number alone, so every player with the mod sees the same
// fog and the same storm at the same time without a word sent over the network. Within a round it follows the phases:
// fog is thickest in the morning (harvest) and thins while you build. Storms and showers are cells of their own (see
// Thunder): each gathers somewhere, drifts with the wind, rains and dies away, so it may pass over your island or miss it.
internal static class Sky
{
    public static bool InMatch;
    public static Kind Kind { get; private set; } = Kind.Clear;
    public static float Strength { get; private set; }     // how strong this round's weather gets (0..1)
    public static float Level { get; private set; }        // how strong it is right now (0..1), eased
    public static MatchPhase Phase { get; private set; } = MatchPhase.None;
    public static float PhaseStart { get; private set; }
    public static float RoundStart { get; private set; }
    public static int Round { get; private set; } = -1;
    public static Vector3 MapCentre { get; private set; }
    public static float MapRadius { get; private set; } = 60f;
    public static int Seed { get; private set; }
    public static bool Winter { get; private set; }

    public static Vector3 Drift = Vector3.right;     // the round's prevailing wind, the same for everyone

    static string _forced;
    static float _forcedStrength;
    static bool _effectsOn;

    public static void OnIslands()
    {
        InMatch = true;
        Ground.Refresh();
        MapSeed();
        Phase = Core.Match.Phase;
        PhaseStart = RoundStart = Time.time;
        Plan(Math.Max(1, Core.Match.Turn));
    }

    public static void OnEnd()
    {
        InMatch = false;
        Off();
        Plugin.Try("waves clear", Waves.Clear);
        Round = -1;
    }

    public static void OnPhase(MatchPhase phase)
    {
        Phase = phase;
        PhaseStart = Time.time;
        int turn = Math.Max(1, Core.Match.Turn);
        if (phase == MatchPhase.Harvest || turn != Round)
        {
            if (turn != Round) Plan(turn);
            if (phase == MatchPhase.Harvest) RoundStart = Time.time;
        }
    }

    // Every effect back to how the game had it.
    public static void Off()
    {
        Plugin.Try("day off", Day.Restore);
        Plugin.Try("sun off", Sun.Restore);
        Plugin.Try("fog off", Haze.Restore);
        Plugin.Try("clouds off", Overcast.Restore);
        Plugin.Try("storm off", Storm.Clear);
        Plugin.Try("storms off", Thunder.Clear);
        Plugin.Try("night off", Night.Restore);
        Plugin.Try("fires off", Fires.Restore);
        Plugin.Try("wet off", Wet.Clear);
        Plugin.Try("sway off", Sway.Restore);
        Plugin.Try("twister off", Twister.Clear);
        Plugin.Try("bits off", Bits.Clear);
        Plugin.Try("waves off", Waves.Off);
        _effectsOn = false;
        Level = 0f;
    }

    public static void Force(string kind, float strength)
    {
        _forced = kind;
        _forcedStrength = Mathf.Clamp01(strength);
        if (kind != null && Enum.TryParse<Kind>(kind, true, out var k))
        {
            Kind = k;
            Strength = _forcedStrength;
            // A storm or a shower right over the view, already grown.
            if (k == Kind.Storm) Thunder.Test(View.Focus, true, 170f, 10, 50f, false);
            if (k == Kind.Rain) Thunder.Test(View.Focus, false, 120f, 0, 35f, false);
            Plugin.L.LogInfo($"Weather forced: {Kind} {Strength:0.00}.");
        }
        else if (kind == null && Round > 0) Plan(Round);
    }

    public static string Describe() => $"round {Round}, {Kind} {Strength:0.00} now {Level:0.00}, phase {Phase}, hour {Day.Hour:0.0}, fog {Haze.Amount:0.00}, rain {Storm.Raining:0.00}, bits {Bits.Alive}, twister {Twister.Active}; {Thunder.Describe(Time.time)}";

    // Same on every computer: island names and where they lie.
    static void MapSeed()
    {
        var names = new List<string>();
        Vector3 sum = Vector3.zero;
        int n = 0;
        foreach (var g in Ground.All)
        {
            Vector3 p = g.transform.position;
            names.Add($"{g.name}@{Mathf.RoundToInt(p.x)},{Mathf.RoundToInt(p.z)}");
            var size = g.size;
            sum += p + new Vector3(size.x * 0.5f, 0f, size.y * 0.5f);
            n++;
        }
        names.Sort(StringComparer.Ordinal);
        int h = 17;
        foreach (var s in names) foreach (char c in s) h = unchecked(h * 31 + c);
        Seed = h;
        MapCentre = n > 0 ? sum / n : Vector3.zero;
        float r = 30f;
        foreach (var g in Ground.All)
        {
            Vector3 p = g.transform.position;
            var size = g.size;
            r = Mathf.Max(r, (p + new Vector3(size.x * 0.5f, 0f, size.y * 0.5f) - MapCentre).magnitude + 30f);
        }
        MapRadius = r;
    }

    public static System.Random RandomFor(int round, int salt) => new(unchecked(Seed * 7919 + round * 104729 + salt * 15485863));

    static void Plan(int turn)
    {
        Round = turn;
        Winter = SeasonsWinter(turn);
        if (_forced != null) return;
        var rng = RandomFor(turn, 1);
        float stormy = Plugin.Storminess.Value;
        // Weights of clear, cloudy, fog, rain, storm.
        float[] w = { 42f, 20f, 16f, 12f * stormy, 10f * stormy };
        if (turn <= 1) w = new[] { 60f, 20f, 20f, 0f, 0f };   // the first round starts gently
        float total = 0f; foreach (var x in w) total += x;
        float pick = (float)rng.NextDouble() * total;
        int k = 0;
        while (k < w.Length - 1 && pick > w[k]) { pick -= w[k]; k++; }
        Kind = (Kind)k;
        Strength = Kind == Kind.Clear ? 0f : 0.55f + 0.45f * (float)rng.NextDouble();
        // The round's wind: storms drift with it.
        float a = (float)rng.NextDouble() * Mathf.PI * 2f;
        Drift = new Vector3(Mathf.Cos(a), 0f, Mathf.Sin(a));
        Wind.Base = a;
        Plugin.L.LogInfo($"Round {turn}: {Kind} {Strength:0.00}{(Winter ? " (winter)" : "")}.");
        Thunder.Plan(turn, Kind, Winter);
    }

    // With Dice Seasons installed, winter brings its snow: then the weather has no rain.
    static bool SeasonsWinter(int turn)
    {
        if (!IL2CPPChainloader.Instance.Plugins.ContainsKey("dicekingdoms.seasons")) return false;
        int per = 3;
        try
        {
            var t = Type.GetType("Seasons.Season, DiceSeasons");
            var f = t?.GetField("TurnsPerSeason", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
            if (f != null) per = Convert.ToInt32(f.GetValue(null));
        }
        catch (Exception) { }
        return ((Math.Max(1, turn) - 1) / Math.Max(1, per)) % 4 == 3;
    }

    // How strong the weather wants to be at this point of the round (before Strength).
    static float Envelope(float t)
    {
        float age = t - PhaseStart;
        switch (Kind)
        {
            case Kind.Fog:
                return Phase switch
                {
                    MatchPhase.Start or MatchPhase.Harvest => 1f,
                    MatchPhase.Disasters => 0.8f,
                    MatchPhase.Build => Mathf.Lerp(0.6f, 0.3f, Mathf.Clamp01(age / 90f)),
                    MatchPhase.Combat => 0.5f,
                    _ => 0.6f,
                };
            case Kind.Rain:
            case Kind.Storm:
                return Phase switch
                {
                    MatchPhase.Start or MatchPhase.Harvest => 0.35f,
                    MatchPhase.Disasters => 0.75f,
                    MatchPhase.Build => 1f,
                    MatchPhase.Combat => 0.7f,
                    _ => 0.5f,
                };
            case Kind.Cloudy: return 0.8f;
            default: return 0f;
        }
    }

    public static void Frame(float dt, float t)
    {
        if (!InMatch) return;
        if (Plugin.AllOff) { if (_effectsOn) Off(); return; }
        _effectsOn = true;
        float target = (_forced != null ? 1f : Envelope(t)) * Strength;   // a forced preview is at its height at once
        Level = Mathf.MoveTowards(Level, target, dt * (_forced != null ? 0.3f : 0.06f));
        Day.Frame(dt, t);
        Sun.Frame(dt, t);
        Night.Frame(dt, t); Driver.Lap(2);
        Fires.Frame(dt, t);
        Thunder.Frame(dt, t);
        Haze.Frame(dt, t); Driver.Lap(3);
        Overcast.Frame(dt, t);
        Storm.Frame(dt, t); Driver.Lap(4);
        Plugin.Try("sea waves", () => Waves.Frame(dt, t)); Driver.Lap(6);
        Wet.Frame(dt, t); Driver.Lap(6);
        Sway.Frame(dt, t);
        Bits.Frame(dt, t); Rain.Frame(dt, t); Driver.Lap(4);
        Twister.Frame(dt, t); Driver.Lap(5);
    }

    public static float FogLevel => Mathf.Max(Kind == Kind.Fog ? Level : Kind == Kind.Cloudy ? Level * 0.15f : 0f, Thunder.RainHere * 0.25f);
    public static float CloudLevel => Mathf.Max(Kind switch { Kind.Cloudy => Level * 0.7f, Kind.Rain => Level * 0.6f, Kind.Storm => Level * 0.7f, Kind.Fog => Level * 0.3f, _ => 0f }, Thunder.DarkHere);
    public static float RainLevel => Winter ? 0f : Thunder.RainHere;
    public static float StormLevel => Thunder.DarkHere;
}
