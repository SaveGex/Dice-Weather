using System;
using System.Collections.Generic;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP;
using HarmonyLib;
using UnityEngine;
using Core = DiceModders.ModCore.ModCore;

namespace Weather;

[BepInPlugin(Id, "Dice Weather", Number)]
[BepInDependency("DiceModders.ModCore")]
public sealed class Plugin : BasePlugin
{
    public const string Id = "dicekingdoms.weather", Number = "0.1.0";
    internal static ManualLogSource L;
    internal static ConfigEntry<bool> TestCommands, AutoUpdate, DayNight, Fog, Clouds, Rain, Lightning, Gusts, Twisters, StormSea, NightLights, NightMist, WetGround, FireLight, Sunlight, SeaWaves;
    internal static ConfigEntry<float> FogMax, Storminess, HarvestHour, DisastersHour, BuildHour, CombatHour;
    // Plan B: one key turns every effect off at once, in the middle of a match.
    internal static bool AllOff;
    static readonly HashSet<string> Reported = new();

    public override void Load()
    {
        L = Log;
        // Looks only: players without the mod can play with players who have it.
        var on = Core.Mods.Switch(Config, false, true, "Weather: fog, storms with rain and lightning, tornadoes and waterspouts, day and night. Looks only.");
        DayNight = Config.Bind("DayAndNight", "Enabled", true, "Day and night follow the round: morning at the harvest, midday at the disasters, afternoon into golden hour while you build, evening and night during combat.");
        HarvestHour = Config.Bind("DayAndNight", "HarvestHour", 8f, "Hour of the day (0-24) when the harvest begins.");
        DisastersHour = Config.Bind("DayAndNight", "DisastersHour", 12f, "Hour of the day when the disasters begin.");
        BuildHour = Config.Bind("DayAndNight", "BuildHour", 14.5f, "Hour of the day when building begins; it runs on toward golden hour (about 18:00) by its end.");
        CombatHour = Config.Bind("DayAndNight", "CombatHour", 19.5f, "Hour of the day when combat begins; night falls while it goes on, and dawn comes with the next harvest.");
        Fog = Config.Bind("Effects", "Fog", true, "Fog banks that drift in now and then, thickest in the morning.");
        FogMax = Config.Bind("Effects", "FogMaxDensity", 0.6f, new ConfigDescription("How thick the fog may get: 0 none, 1 thick enough to hide much of an island.", new AcceptableValueRange<float>(0f, 1f)));
        Clouds = Config.Bind("Effects", "StormClouds", true, "Storm clouds: a towering dark cloud for each storm (seen when the camera is far out), the picture darkening under it, the game's clouds thickening.");
        Rain = Config.Bind("Effects", "Rain", true, "Rain under storms: clear glinting drops with splashes, and a grey curtain of rain under the cloud.");
        StormSea = Config.Bind("Effects", "StormSea", true, "Rougher, darker sea with white horses under a storm.");
        SeaWaves = Config.Bind("Effects", "SeaWaves", false, "Experimental, off by default. Low-poly swell on the open sea: faceted waves running with the wind that catch the light, higher and breaking into white caps under storms, calming near the islands.");
        Lightning = Config.Bind("Effects", "Lightning", true, "Lightning from storms; a struck tree or building crackles with sparks for a moment (nothing is harmed).");
        Gusts = Config.Bind("Effects", "Gusts", true, "Strong gusts ahead of a storm.");
        Twisters = Config.Bind("Effects", "Twisters", true, "Now and then a strong storm drops a tornado onto the land, or a waterspout onto the sea.");
        NightLights = Config.Bind("Effects", "NightLights", true, "At night light falls from the lit windows (the nearest with shadows), torches burn on the towers and villagers carry lanterns.");
        FireLight = Config.Bind("Effects", "FireLight", true, "Burning buildings show flames, embers and flares, and cast a warm flickering light with shadows.");
        NightMist = Config.Bind("Effects", "NightMist", true, "A low mist at night, in which the lights glow.");
        WetGround = Config.Bind("Effects", "WetGround", true, "Rain water on the land: the ground darkens where it rains and dries in patches; the water runs downhill and with the wind into puddles that mirror the sky and glint in the sun and lamplight, spills off the islands' edges in little streams, and dries in the sun.");
        Sunlight = Config.Bind("Effects", "Sunlight", true, "Fuller daylight: a warm low sun at dawn and dusk, deeper shadows lit by the sky, shade in corners and under trees (ambient occlusion), contact shadows for small things, sharper shadows near the camera, the shadows of fair-weather clouds drifting over the land, and broken cloud round storms (a weaker sun, cloud shadows close together, patches of sun between).");
        Storminess = Config.Bind("Effects", "Storminess", 1f, new ConfigDescription("How often bad weather comes: 0 never, 1 normal, 2 often.", new AcceptableValueRange<float>(0f, 2f)));
        TestCommands = Config.Bind("Debug", "TestCommands", false, "Runs the lines written to BepInEx/cache/weather/cmd.txt (weather previews, screenshots, probes). For tuning and testing only.");
        AutoUpdate = Config.Bind("Updates", "AutoUpdate", true, "Looks for a newer version on GitHub when the game starts and puts it in place for the next start.");
        if (!on.IsOn) { Log.LogInfo("Switched off in the config."); return; }
        var harmony = new Harmony(Id);
        try { harmony.CreateClassProcessor(typeof(WeatherTextHook)).Patch(); }
        catch (Exception e) { Log.LogError("Update text hook not installed: " + e); }
        Core.Hotkeys.Add(Config, "AllWeatherOff", "All weather effects off or on again (if something looks wrong)", "F10", () => Try("all off", () =>
        {
            AllOff = !AllOff;
            Log.LogInfo(AllOff ? "All weather off." : "Weather on again.");
            if (AllOff) Sky.Off();
        }));
        Core.Match.IslandsSpawned += () => Try("islands", Sky.OnIslands);
        Core.Match.Rejoined += () => Try("rejoin", Sky.OnIslands);
        Core.Match.Ended += () => Try("end", Sky.OnEnd);
        Core.Match.Reset += () => Try("reset", Sky.OnEnd);
        Core.Match.PhaseEntered += phase => Try("phase", () => Sky.OnPhase(phase));
        AddComponent<Driver>();
        Updater.Start(AutoUpdate.Value);
        Log.LogInfo("Weather ready.");
    }

    internal static void Try(string what, Action action)
    {
        try { action(); } catch (Exception e) { Report(what, e); }
    }

    internal static void Report(string what, Exception e)
    {
        if (Reported.Add(what + e.GetType().Name)) L.LogError(what + ": " + e);
    }
}

public sealed class Driver : MonoBehaviour
{
    public Driver(IntPtr pointer) : base(pointer) { }
    public static int Frames;
    public static float Seconds, Worst;
    public static readonly long[] Spent = new long[7];
    public static readonly string[] Parts = { "view", "sky", "day", "fog", "storm", "twister", "water" };
    static long _mark;
    float _next;

    public static void Lap(int part) { long now = System.Diagnostics.Stopwatch.GetTimestamp(); Spent[part] += now - _mark; _mark = now; }

    public static string Report()
    {
        var sb = new System.Text.StringBuilder();
        for (int i = 0; i < Spent.Length; i++)
            sb.Append($"{Parts[i]} {Spent[i] * 1000.0 / System.Diagnostics.Stopwatch.Frequency / Math.Max(Frames, 1):0.00} ");
        return sb.ToString().TrimEnd();
    }

    void Update()
    {
        float dt = Time.deltaTime, t = Time.time;
        Frames++; Seconds += Time.unscaledDeltaTime; Worst = Math.Max(Worst, Time.unscaledDeltaTime);
        _mark = System.Diagnostics.Stopwatch.GetTimestamp();
        try
        {
            View.Update();
            Wind.Update(t);
            Lap(0);
            Sky.Frame(dt, t);
        }
        catch (Exception e) { Plugin.Report("frame", e); }
        try { Updater.Frame(); } catch (Exception e) { Plugin.Report("update message", e); }
        if (Time.unscaledTime < _next) return;
        _next = Time.unscaledTime + 0.5f;
        try { Commands.Poll(); Ground.Tick(); } catch (Exception e) { Plugin.Report("tick", e); }
    }
}
