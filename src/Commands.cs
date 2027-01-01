using System;
using System.IO;
using System.Linq;
using System.Text;
using BepInEx;
using DiceKingdoms.Environment;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.HighDefinition;
using Object = UnityEngine.Object;

namespace Weather;

// For testing without touching the game: lines written to BepInEx/cache/weather/cmd.txt are run once and the file is
// removed. Only looks and pictures: nothing here can change the match.
//   shot NAME          picture of the game into BepInEx/cache/weather/NAME.png
//   fps                frames per second since the last "fps", and time spent in each part of the mod
//   env                what the game's sky, clouds, lights and volumes are like, into env.txt
//   weather KIND [S]   force clear|cloudy|fog|rain|storm (S = strength 0..1), "weather off" back to the schedule
//   hour H             force the hour of the day (0..24), "hour off" back to the round
//   fogtest [M H B]    fog mean free path, height and bank mean free path by hand (none: back to the weather)
//   bolt               a lightning strike near the middle of the view
//   twister land|sea   a tornado or a waterspout near the middle of the view
//   look X Z [R]       fly the game's camera to a point
//   clouds ...         how the game's clouds drift (see below); casters [R]: what casts the sun's shadows, casters.txt
internal static class Commands
{
    static readonly string Dir = Path.Combine(Paths.CachePath, "weather");
    static readonly string File_ = Path.Combine(Dir, "cmd.txt");
    static readonly System.Globalization.CultureInfo Inv = System.Globalization.CultureInfo.InvariantCulture;

    public static void Poll()
    {
        if (!Plugin.TestCommands.Value || !File.Exists(File_)) return;
        string[] lines;
        try { lines = File.ReadAllLines(File_); File.Delete(File_); } catch (Exception) { return; }
        foreach (var raw in lines)
        {
            var parts = raw.Trim().Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0) continue;
            string arg = parts.Length > 1 ? parts[1].Trim() : "";
            var a = arg.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            Plugin.L.LogInfo("Test command: " + raw.Trim());
            try
            {
                switch (parts[0])
                {
                    case "shot":
                        Directory.CreateDirectory(Dir);
                        ScreenCapture.CaptureScreenshot(Path.Combine(Dir, (arg.Length > 0 ? arg : "shot") + ".png"));
                        break;
                    case "fps":
                        Plugin.L.LogInfo($"FPS {Driver.Frames / Math.Max(Driver.Seconds, 0.001f):0.0} (worst frame {Driver.Worst * 1000f:0} ms, {Driver.Frames} frames); {Sky.Describe()}; ms per frame: {Driver.Report()}");
                        Driver.Frames = 0; Driver.Seconds = 0; Driver.Worst = 0; Array.Clear(Driver.Spent, 0, Driver.Spent.Length);
                        break;
                    case "env": Env(); break;
                    case "weather":
                        if (a.Length == 0 || a[0] == "off") Sky.Force(null, 0f);
                        else Sky.Force(a[0], a.Length > 1 ? float.Parse(a[1], Inv) : 1f);
                        break;
                    case "hour":
                        Day.ForcedHour = a.Length == 0 || a[0] == "off" ? -1f : float.Parse(a[0], Inv);
                        break;
                    case "fogtest":
                        Haze.TestMfp = a.Length > 0 ? float.Parse(a[0], Inv) : -1f;
                        Haze.TestHeight = a.Length > 1 ? float.Parse(a[1], Inv) : -1f;
                        Haze.TestBank = a.Length > 2 ? float.Parse(a[2], Inv) : -1f;
                        break;
                    case "probe": Probe(); break;
                    case "probe2": Probe2(); break;
                    case "clouds":
                        // clouds [steer 0/1 | speed S | vel X Z | old 0/1 | deform D]: how the game's clouds drift (test): steered
                        // with the round's wind or left to the game, at what pace, a fixed drift, the old storm speed-up.
                        if (a.Length > 1 && a[0] == "steer") Overcast.Steer = a[1] != "0";
                        if (a.Length > 1 && a[0] == "speed") Overcast.SteerSpeed = float.Parse(a[1], Inv);
                        if (a.Length > 1 && a[0] == "old") Overcast.OldWind = a[1] != "0";
                        if (a.Length > 1 && a[0] == "deform") Overcast.TestDeform = float.Parse(a[1], Inv);
                        if (a.Length > 0 && a[0] == "vel") { Overcast.TestVel = a.Length > 2 ? new Vector3(float.Parse(a[1], Inv), 0f, float.Parse(a[2], Inv)) : null; if (a.Length <= 2) Overcast.Steering = Vector3.zero; }
                        Plugin.L.LogInfo(Overcast.Probe());
                        break;
                    case "casters": Plugin.L.LogInfo(Sun.Casters(a.Length > 0 ? float.Parse(a[0], Inv) : 8f)); break;
                    case "water": WaterInfo(); break;
                    case "glass": Glass(); break;
                    case "find":
                    {
                        // Game types that have a member with this name.
                        var sb = new StringBuilder();
                        foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
                        {
                            if (!asm.GetName().Name.StartsWith("DiceKingdoms") && !asm.GetName().Name.StartsWith("Assembly-CSharp")) continue;
                            Type[] types;
                            try { types = asm.GetTypes(); } catch (System.Reflection.ReflectionTypeLoadException e) { types = e.Types.Where(x => x != null).ToArray(); }
                            foreach (var ty in types)
                                foreach (var mem in ty.GetMembers(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.DeclaredOnly))
                                    if (mem.Name.IndexOf(arg, StringComparison.OrdinalIgnoreCase) >= 0) sb.AppendLine($"{ty.FullName}.{mem.Name} ({mem.MemberType})");
                        }
                        Directory.CreateDirectory(Dir);
                        File.WriteAllText(Path.Combine(Dir, "find.txt"), sb.ToString());
                        break;
                    }
                    case "ui":
                    {
                        // What the interface shows now and whether the game drives the camera, for each phase.
                        var cm = Object.FindObjectOfType<DiceKingdoms.Interface.CameraMovement>();
                        var sb = new StringBuilder($"phase {DiceModders.ModCore.ModCore.Match.Phase} cam enabled {cm?.enabled} focus {(cm != null && cm.focus.HasValue ? "set" : "none")} grabbed {cm?.grabbed}: ");
                        foreach (var c in Object.FindObjectsOfType<Canvas>())
                        {
                            if (!c.isRootCanvas) continue;
                            for (int i = 0; i < c.transform.childCount; i++)
                            {
                                var ch = c.transform.GetChild(i);
                                if (ch.gameObject.activeInHierarchy) sb.Append($"{c.name}/{ch.name} ");
                            }
                        }
                        Plugin.L.LogInfo(sb.ToString());
                        break;
                    }
                    case "cam":
                    {
                        var cm = Object.FindObjectOfType<DiceKingdoms.Interface.CameraMovement>();
                        if (cm == null) break;
                        var keys = cm.pitchCurve != null ? string.Join(" ", cm.pitchCurve.keys.Select(k => $"({k.time:0.0},{k.value:0.0})")) : "";
                        Plugin.L.LogInfo($"Camera heights {cm.minHeight}..{cm.maxHeight}, pitch curve {keys}, now at {View.Cam?.transform.position} looking {View.Cam?.transform.eulerAngles}, focus {View.Focus}");
                        break;
                    }
                    case "members":
                    {
                        // Properties and methods of a game type, by its full name.
                        Type type = null;
                        foreach (var asm in AppDomain.CurrentDomain.GetAssemblies()) { type = asm.GetType(arg); if (type != null) break; }
                        var sb = new StringBuilder($"{arg}: {(type == null ? "not found" : type.AssemblyQualifiedName)}\n");
                        if (type != null)
                        {
                            foreach (var pr in type.GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.DeclaredOnly))
                                sb.AppendLine($"  property {pr.Name}: {pr.PropertyType.Name}");
                            foreach (var m in type.GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.DeclaredOnly))
                                if (!m.Name.StartsWith("get_") && !m.Name.StartsWith("set_")) sb.AppendLine($"  method {m.Name}({string.Join(", ", m.GetParameters().Select(x => x.ParameterType.Name + " " + x.Name))})");
                        }
                        Directory.CreateDirectory(Dir);
                        File.WriteAllText(Path.Combine(Dir, "members.txt"), sb.ToString());
                        break;
                    }
                    case "tornadoes":
                    {
                        var sb = new StringBuilder();
                        foreach (var pr in typeof(DiceKingdoms.Interface.TornadoVisual).GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.DeclaredOnly))
                            sb.AppendLine($"  property {pr.Name}: {pr.PropertyType.Name}");
                        foreach (var m in typeof(DiceKingdoms.Interface.TornadoVisual).GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.DeclaredOnly))
                            sb.AppendLine($"  method {m.Name}({string.Join(", ", m.GetParameters().Select(x => x.ParameterType.Name + " " + x.Name))})");
                        foreach (var tv in Resources.FindObjectsOfTypeAll<DiceKingdoms.Interface.TornadoVisual>())
                        {
                            sb.AppendLine($"TornadoVisual '{tv.name}' scene {tv.gameObject.scene.IsValid()} active {tv.gameObject.activeInHierarchy}");
                            foreach (var tr in tv.GetComponentsInChildren<Transform>(true))
                            {
                                var comps = string.Join(",", tr.GetComponents<Component>().Select(c => c.GetIl2CppType().Name));
                                sb.AppendLine($"    {tr.name} [{comps}] local {tr.localPosition} scale {tr.localScale}");
                            }
                        }
                        Directory.CreateDirectory(Dir);
                        File.WriteAllText(Path.Combine(Dir, "tornado.txt"), sb.ToString());
                        break;
                    }
                    case "banks": Plugin.L.LogInfo(Haze.Banks_()); break;
                    case "bankhere": Haze.BankHere(); break;
                    case "nomask": Haze.NoMask(); break;
                    case "mask":
                        Haze.MaskFormat = (TextureFormat)Enum.Parse(typeof(TextureFormat), a[0], true);
                        Haze.MaskMips = a.Length > 1 && a[1] == "mips";
                        Haze.MaskSize = a.Length > 2 ? int.Parse(a[2]) : 32;
                        Haze.RemakeMask();
                        break;
                    case "bolt":
                        // bolt [shot name]: a strike at the view; with a name, a screenshot of it in the same breath.
                        Storm.TestBolt(View.Focus);
                        if (a.Length > 0)
                        {
                            Directory.CreateDirectory(Dir);
                            ScreenCapture.CaptureScreenshot(Path.Combine(Dir, a[0] + ".png"));
                        }
                        break;
                    case "twister": Twister.Test(View.Focus, a.Length > 0 && a[0] == "sea", a.Length > 0 && a[a.Length - 1] == "still"); break;
                    case "tw": Plugin.L.LogInfo(Twister.Describe()); break;
                    case "wind":
                    {
                        // wind: the wind at the view, as the rain falls in it (to compare with Dice Seasons' "wind").
                        var wv = Wind.Sample(View.Focus, out float wg);
                        Plugin.L.LogInfo($"Wind at the view {View.Focus}: ({wv.x:0.00}, {wv.z:0.00}) gust {wg:0.00}, storm sway {Sway.Describe()}");
                        break;
                    }
                    case "twpin": if (a.Length > 0 && a[0] == "house") Twister.PinToHouse(View.Focus); else Twister.PinTo(View.Focus); break;
                    case "cell":
                        // cell [thunder|shower] [life seconds] [strikes] [age]: a storm over the view from its first moment.
                        Thunder.Test(View.Focus, a.Length == 0 || a[0] != "shower", a.Length > 1 ? float.Parse(a[1], Inv) : 120f,
                            a.Length > 2 ? int.Parse(a[2], Inv) : 6, a.Length > 3 ? float.Parse(a[3], Inv) : 0f, false);
                        break;
                    case "cells": Plugin.L.LogInfo(Thunder.Describe(Time.time)); break;
                    case "wset":
                    {
                        // wset NAME VALUE: set a float on the sea's material straight away (test); wget NAME reads it.
                        var wm = Thunder.WaterMat;
                        if (wm != null && a.Length > 1) wm.SetFloat(a[0], float.Parse(a[1], Inv));
                        if (wm != null && a.Length > 0) Plugin.L.LogInfo($"Water {a[0]} = {wm.GetFloat(a[0])}, foam colour {wm.GetColor("_FoamColor")}, foam scale {wm.GetFloat("_SeaFoamScale")}");
                        break;
                    }
                    case "sea":
                    {
                        // sea KEY VALUE: tune the rough sea under storms.
                        float v = a.Length > 1 ? float.Parse(a[1], Inv) : 0f;
                        switch (a.Length > 0 ? a[0] : "")
                        {
                            case "amp": Thunder.SeaAmp = v; break;
                            case "scale": Thunder.SeaScale = v; break;
                            case "time": Thunder.SeaTime = v; break;
                            case "foam": Thunder.FoamThr = v; break;
                            case "foamscale": Thunder.FoamScale = v; break;
                            case "foamtime": Thunder.FoamTime = v; break;
                            case "dark": Thunder.SeaDark = v; break;
                            case "lift": Thunder.SeaLift = v; break;
                            case "sink": Thunder.SeaLandSink = v > 0f; break;
                        }
                        Thunder.SeaRetune();
                        Plugin.L.LogInfo($"Storm sea: amp {Thunder.SeaAmp} scale {Thunder.SeaScale} time {Thunder.SeaTime} foam {Thunder.FoamThr} foamscale {Thunder.FoamScale} foamtime {Thunder.FoamTime} dark {Thunder.SeaDark} lift {Thunder.SeaLift} sink {Thunder.SeaLandSink}");
                        break;
                    }
                    case "waves":
                    {
                        // waves [on|off|probe|KEY VALUE]: the low-poly swell on the open sea (test).
                        string key = a.Length > 0 ? a[0] : "";
                        float v = a.Length > 1 ? float.Parse(a[1], Inv) : 0f;
                        switch (key)
                        {
                            case "on": Waves.Test = true; break;
                            case "off": Waves.Test = false; break;
                            case "probe": Waves.Probe(Dir); break;
                            case "step": Waves.Step = v; Waves.AutoStep = false; break;
                            case "auto": Waves.AutoStep = v > 0f; break;
                            case "n": Waves.N = (int)v; break;
                            case "calm": Waves.Calm = v; break;
                            case "breeze": Waves.Breeze = v; break;
                            case "rough": Waves.Rough = v; break;
                            case "len": Waves.Len = v; break;
                            case "speed": Waves.Speed = v; break;
                            case "choppy": Waves.Choppy = v; break;
                            case "g": Waves.G = v; break;
                            case "lit": Waves.Lit = v; break;
                            case "sky": Waves.Mirror = v; break;
                            case "glint": Waves.Glint = v; break;
                            case "glintw": Waves.GlintW = v; break;
                            case "sparkle": Waves.Sparkle = v; break;
                            case "glintmax": Waves.GlintMax = v; break;
                            case "cap": Waves.Cap = v; break;
                            case "foamj": Waves.FoamJ = v; break;
                            case "foammin": Waves.FoamMin = v; break;
                            case "capat": Waves.CapAt = v; break;
                            case "density": Waves.Density = v; break;
                            case "vary": Waves.Vary = v; break;
                            case "boost": Waves.Boost = v; break;
                            case "force": Waves.Force = v; break;
                            case "rate": Waves.Rate = v; break;
                        }
                        Plugin.L.LogInfo(Waves.Describe());
                        break;
                    }
                    case "storms": Thunder.Clear(); break;
                    case "lamps": if (a.Length > 0) Night.Lumens = float.Parse(a[0], Inv); break;
                    case "night": Plugin.L.LogInfo(Night.Describe()); break;
                    case "budget":
                    {
                        // budget [N [REACH]]: how many window lights may be on at once, and how far they reach against
                        // their first sizes (test); HDRP's own limits on lights.
                        if (a.Length > 0) Night.Budget = int.Parse(a[0], Inv);
                        if (a.Length > 1) { Night.Reach = float.Parse(a[1], Inv); Night.Rescan(); }
                        var ll = UnityEngine.Rendering.HighDefinition.HDRenderPipeline.currentAsset.currentPlatformRenderPipelineSettings.lightLoopSettings;
                        Plugin.L.LogInfo($"Window light budget {Night.Budget}, reach {Night.Reach}; HDRP: punctual lights on screen {ll.maxPunctualLightsOnScreen}, per cluster cell {ll.maxLightsPerClusterCell}. {Night.Describe()}");
                        break;
                    }
                    case "fire": Plugin.L.LogInfo(Fires.Test(a.Length > 0 ? float.Parse(a[0], Inv) : 0.25f)); break;
                    case "fires": Plugin.L.LogInfo(Fires.Describe()); break;
                    case "firelm": if (a.Length > 0) Fires.Lumens = float.Parse(a[0], Inv); break;
                    case "tint": Plugin.L.LogInfo(Night.TestTint(a.Length > 0 ? a[0] : "sick")); break;
                    case "sun":
                        // sun [BOOST SKYLIGHT AO FAIR FAIRDEPTH]: tune the daylight (test); -1 leaves a value.
                        // sun shadow KEY VALUE: the sun's shadows (contact, normal, slope, lambda, fit, res).
                        if (a.Length > 0 && a[0] == "shadow")
                        {
                            Plugin.L.LogInfo(Sun.Shadow(a.Length > 1 ? a[1] : "", a.Length > 2 ? float.Parse(a[2], Inv) : 0f));
                            Plugin.L.LogInfo(Sun.Describe());
                            break;
                        }
                        if (a.Length > 0 && a[0] != "-1") Sun.Boost = float.Parse(a[0], Inv);
                        if (a.Length > 1 && a[1] != "-1") Sun.SkyLight = float.Parse(a[1], Inv);
                        if (a.Length > 2 && a[2] != "-1") Sun.Occlusion = float.Parse(a[2], Inv);
                        if (a.Length > 3) Sun.TestFair = float.Parse(a[3], Inv);
                        if (a.Length > 4) Overcast.FairThreshold = float.Parse(a[4], Inv);
                        if (a.Length > 5) Sun.Glow = float.Parse(a[5], Inv);
                        if (a.Length > 6) Sun.FitShadows = a[6] != "0";
                        if (a.Length > 7) Sun.CloudCover = float.Parse(a[7], Inv);
                        if (a.Length > 8) Sun.TestFringe = float.Parse(a[8], Inv);
                        if (a.Length > 9) { Sun.ShadowRes = int.Parse(a[9], Inv); Sun.Restore(); }
                        Plugin.L.LogInfo(Sun.Describe());
                        break;
                    case "soak": Wet.Soak(a.Length > 0 ? float.Parse(a[0], Inv) : 0.02f, a.Length > 1 ? float.Parse(a[1], Inv) : 12f, a.Length > 3 ? float.Parse(a[2], Inv) : float.NaN, a.Length > 3 ? float.Parse(a[3], Inv) : float.NaN); break;
                    case "wet":
                        // wet [GLOSS SKYCOVER FILMCOVER SSR SKYBOOST WETEDGE WETDEEP ROWMIX PAPER DEEPDARK GLINT] (-1 leaves one): tune the puddles and say
                        // how much water lies about (test).
                        if (a.Length > 0 && a[0] != "-1") { Wet.Gloss = float.Parse(a[0], Inv); Wet.Restyle(); }
                        if (a.Length > 1 && a[1] != "-1") Wet.SkyCover = float.Parse(a[1], Inv);
                        if (a.Length > 2 && a[2] != "-1") Wet.FilmCover = float.Parse(a[2], Inv);
                        if (a.Length > 3 && a[3] != "-1") Wet.Reflections = a[3] != "0";
                        if (a.Length > 4 && a[4] != "-1") Wet.SkyBoost = float.Parse(a[4], Inv);
                        if (a.Length > 5 && a[5] != "-1") { Wet.WetEdge = float.Parse(a[5], Inv); Wet.Retint(); }
                        if (a.Length > 6 && a[6] != "-1") { Wet.WetDeep = float.Parse(a[6], Inv); Wet.Retint(); }
                        if (a.Length > 7 && a[7] != "-1") { Wet.RowMix = float.Parse(a[7], Inv); Wet.Retint(); }
                        if (a.Length > 8 && a[8] != "-1") { Wet.PaperBody = a[8] != "0"; Wet.Rebuild(); }
                        if (a.Length > 9 && a[9] != "-1") Wet.DeepDark = float.Parse(a[9], Inv);
                        if (a.Length > 10 && a[10] != "-1") Wet.Glint = float.Parse(a[10], Inv);
                        Plugin.L.LogInfo(Wet.Describe());
                        if (a.Length == 0) Plugin.L.LogInfo(Wet.Colours());
                        break;
                    case "glowhue":
                        // glowhue G B [SMEAR HALO HALOGAIN]: the mirrored lights' colour and soft glow (test).
                        Wet.Hue(float.Parse(a[0], Inv), float.Parse(a[1], Inv));
                        if (a.Length > 2) Wet.SmearGain = float.Parse(a[2], Inv);
                        if (a.Length > 3) Wet.Halo = float.Parse(a[3], Inv);
                        if (a.Length > 4) Wet.HaloGain = float.Parse(a[4], Inv);
                        break;
                    case "glowtest": Plugin.L.LogInfo(Wet.GlowTest(a.Length > 0 ? float.Parse(a[0], Inv) : 0.012f, a.Length > 1 ? float.Parse(a[1], Inv) : 1.2f)); break;
                    case "glow":
                        // glow [GAIN STREAK RING WIN LAMP FIRE FLIP EDGESKY] (-1 leaves one): the lights mirrored in puddles (test).
                        if (a.Length > 0 && a[0] != "-1") Wet.LightGain = float.Parse(a[0], Inv);
                        if (a.Length > 1 && a[1] != "-1") Wet.StreakGain = float.Parse(a[1], Inv);
                        if (a.Length > 2 && a[2] != "-1") Wet.RingGain = float.Parse(a[2], Inv);
                        if (a.Length > 3 && a[3] != "-1") Wet.WinBright = float.Parse(a[3], Inv);
                        if (a.Length > 4 && a[4] != "-1") Wet.LampBright = float.Parse(a[4], Inv);
                        if (a.Length > 5 && a[5] != "-1") Wet.FireBright = float.Parse(a[5], Inv);
                        if (a.Length > 6 && a[6] != "-1") Wet.GlowFlip = a[6] != "0";
                        if (a.Length > 7 && a[7] != "-1") Wet.EdgeSky = float.Parse(a[7], Inv);
                        if (a.Length > 8 && a[8] != "-1") Wet.DebugSpot = a[8] != "0";
                        Plugin.L.LogInfo(Wet.GlowInfo());
                        break;
                    case "sway":
                        // sway HEIGHTCUT POWERCUT: how much a storm lowers the trees' wind height and bend power (test).
                        if (a.Length > 0) Sway.HeightCut = float.Parse(a[0], Inv);
                        if (a.Length > 1) Sway.PowerCut = float.Parse(a[1], Inv);
                        break;
                    case "decal":
                    {
                        // decal: is HDRP's decal shader in the game at all?
                        var sh = Shader.Find("HDRP/Decal");
                        int n = 0;
                        foreach (var x in Resources.FindObjectsOfTypeAll<Shader>()) if (x.name.Contains("Decal")) { n++; Plugin.L.LogInfo($"Shader '{x.name}'"); }
                        Plugin.L.LogInfo($"HDRP/Decal {(sh != null ? "found" : "missing")}, {n} decal shaders loaded.");
                        break;
                    }
                    case "mist":
                        // mist COVER HEIGHT FILM BRIGHT (-1 leaves one): tune the fog sheet (test).
                        if (a.Length > 0 && a[0] != "-1") Mist.Cover = float.Parse(a[0], Inv);
                        if (a.Length > 1 && a[1] != "-1") Mist.Height = float.Parse(a[1], Inv);
                        if (a.Length > 2 && a[2] != "-1") Mist.Film = float.Parse(a[2], Inv);
                        if (a.Length > 3 && a[3] != "-1") Mist.Bright = float.Parse(a[3], Inv);
                        Plugin.L.LogInfo($"Fog sheet: cover {Mist.Cover} height {Mist.Height} film {Mist.Film} bright {Mist.Bright}, shown {Mist.Shown:0.00}; {Haze.Banks_()}");
                        break;
                    case "curtains":
                        // curtains COVER SPRAY NEARFADE (-1 leaves one): tune the far rain (test).
                        if (a.Length > 0 && a[0] != "-1") Shafts.Cover = float.Parse(a[0], Inv);
                        if (a.Length > 1 && a[1] != "-1") Shafts.Spray = float.Parse(a[1], Inv);
                        if (a.Length > 2 && a[2] != "-1") Shafts.NearFade = float.Parse(a[2], Inv);
                        Plugin.L.LogInfo($"Rain curtains: {Shafts.Drawn} drawn, cover {Shafts.Cover} spray {Shafts.Spray} near fade {Shafts.NearFade}");
                        break;
                    case "camy":
                    {
                        // camy Y: lift the game's camera rig to this height (test), to see the view zoomed further out.
                        var cm2 = Object.FindObjectOfType<DiceKingdoms.Interface.CameraMovement>();
                        if (cm2 == null) break;
                        var tr2 = cm2.transform;
                        var p2 = (Vector3)tr2.position;
                        p2.y = float.Parse(a[0], Inv);
                        tr2.position = p2;
                        Plugin.L.LogInfo($"Camera rig at {tr2.position}, camera at {View.Cam?.transform.position}, heights {cm2.minHeight}..{cm2.maxHeight}");
                        break;
                    }
                    case "look":
                    {
                        var at = new Vector3(float.Parse(a[0], Inv), 0f, float.Parse(a[1], Inv));
                        float radius = Math.Max(a.Length > 2 ? float.Parse(a[2], Inv) : 3f, 2f);
                        var cm = Object.FindObjectOfType<DiceKingdoms.Interface.CameraMovement>();
                        if (cm == null) break;
                        var f = new DiceKingdoms.Interface.CameraMovement.Focus(new Unity.Mathematics.float2(at.x, at.z), radius, Time.time + 0.6f, true);
                        cm.focus = new Il2CppSystem.Nullable<DiceKingdoms.Interface.CameraMovement.Focus>(f);
                        break;
                    }
                }
            }
            catch (Exception e) { Plugin.L.LogWarning($"Test command '{raw.Trim()}' failed: {e.Message}"); }
        }
    }

    // What the game's sky is made of, to know what can be driven.
    static void Env()
    {
        var sb = new StringBuilder();
        foreach (var d in Object.FindObjectsOfType<DayNightCycle>())
        {
            sb.AppendLine($"DayNightCycle '{d.name}': timeOfDay {d.timeOfDay} target {d.targetTimeOfDay}, cloudiness {d.cloudiness} target {d.targetCloudiness}, sunYaw {d.sunYaw}, sunMax {d.sunMaxIntensity}, smoothing {d.timeOfDaySmoothing}/{d.cloudinessSmoothing}");
            sb.AppendLine($"  sun '{d.sun?.name}' intensity {d.sun?.intensity} colour {d.sun?.color} rotation {d.sun?.transform.eulerAngles}");
            Profile(sb, "dayVolume", d.dayVolume);
            Profile(sb, "nightVolume", d.nightVolume);
            if (d.sunIntensity != null) sb.AppendLine("  sunIntensity curve: " + string.Join(" ", d.sunIntensity.keys.Select(k => $"({k.time:0.00},{k.value:0.00})")));
        }
        foreach (var c in Object.FindObjectsOfType<Clouds>())
        {
            var p = c.parameters;
            sb.AppendLine($"Clouds '{c.name}': altitude {p.altitude} grid {p.gridPeriod} maxDistance {p.maxDistance} scale {p.scaleFactor} shadows {p.castShadows} wind {p.windSpeed.x},{p.windSpeed.y} mask scale {p.maskNoiseScale} threshold {p.maskThreshold} transition {p.maskTransition}");
            var m = c.material;
            if (m != null)
            {
                sb.AppendLine($"  material '{m.name}' shader '{m.shader?.name}'");
                foreach (var n in m.GetTexturePropertyNames()) sb.AppendLine($"    texture {n}");
                for (int i = 0; i < m.shader.GetPropertyCount(); i++) sb.AppendLine($"    property {m.shader.GetPropertyName(i)} ({m.shader.GetPropertyType(i)})");
            }
        }
        foreach (var lv in Resources.FindObjectsOfTypeAll<DiceKingdoms.Interface.LightningVisual>())
            sb.AppendLine($"LightningVisual '{lv.name}' scene {lv.gameObject.scene.IsValid()} active {lv.gameObject.activeInHierarchy} bones {lv.bones?.Count} duration {lv.duration} maxDistance {lv.maxDistance}");
        foreach (var v in Object.FindObjectsOfType<Volume>())
            Profile(sb, $"Volume '{v.name}' global {v.isGlobal} priority {v.priority} weight {v.weight}", v);
        foreach (var v in Object.FindObjectsOfType<Volume>())
        {
            var prof = v.sharedProfile;
            if (prof == null) continue;
            foreach (var c in prof.components)
            {
                var ca = c.TryCast<ColorAdjustments>();
                if (ca != null) sb.AppendLine($"ColorAdjustments in '{v.name}'/{prof.name}: postExposure {ca.postExposure.value} ({ca.postExposure.overrideState}) contrast {ca.contrast.value} ({ca.contrast.overrideState}) filter {ca.colorFilter.value} ({ca.colorFilter.overrideState}) hue {ca.hueShift.value} ({ca.hueShift.overrideState}) saturation {ca.saturation.value} ({ca.saturation.overrideState})");
                var ex = c.TryCast<Exposure>();
                if (ex != null) sb.AppendLine($"Exposure in '{v.name}'/{prof.name}: mode {ex.mode.value} fixed {ex.fixedExposure.value} compensation {ex.compensation.value} limits {ex.limitMin.value}..{ex.limitMax.value} metering {ex.meteringMode.value} adaptation {ex.adaptationMode.value}");
                var f = c.TryCast<Fog>();
                if (f == null) continue;
                sb.AppendLine($"Fog in '{v.name}'/{prof.name}: enabled {f.enabled.value} ({f.enabled.overrideState}) volumetric {f.enableVolumetricFog.value} ({f.enableVolumetricFog.overrideState}) mfp {f.meanFreePath.value} ({f.meanFreePath.overrideState}) base {f.baseHeight.value} max {f.maximumHeight.value} albedo {f.albedo.value} colorMode {f.colorMode.value} tint {f.tint.value} mipNear {f.mipFogNear.value} mipFar {f.mipFogFar.value} maxFogDistance {f.maxFogDistance.value} depthExtent {f.depthExtent.value} quality {f.quality.value}");
            }
        }
        foreach (var cam in Object.FindObjectsOfType<Camera>())
        {
            var hd = cam.GetComponent<HDAdditionalCameraData>();
            sb.AppendLine($"Camera '{cam.name}' enabled {cam.isActiveAndEnabled} far {cam.farClipPlane} pos {cam.transform.position} volumeMask {(hd != null ? hd.volumeLayerMask.value : -1)} custom {(hd != null && hd.customRenderingSettings)}");
            if (hd != null)
            {
                var fs = hd.renderingPathCustomFrameSettings;
                sb.AppendLine($"  frame (custom): fog {fs.IsEnabled(FrameSettingsField.AtmosphericScattering)} volumetrics {fs.IsEnabled(FrameSettingsField.Volumetrics)} reprojection {fs.IsEnabled(FrameSettingsField.ReprojectionForVolumetrics)}");
                try
                {
                    var d = HDRenderPipelineGlobalSettings.instance.GetDefaultFrameSettings(FrameSettingsRenderType.Camera);
                    sb.AppendLine($"  frame (default): fog {d.IsEnabled(FrameSettingsField.AtmosphericScattering)} volumetrics {d.IsEnabled(FrameSettingsField.Volumetrics)}");
                }
                catch (Exception e) { sb.AppendLine("  default frame settings: " + e.Message); }
            }
        }
        foreach (var l in Object.FindObjectsOfType<Light>())
            sb.AppendLine($"Light '{l.name}' {l.type} intensity {l.intensity} colour {l.color} shadows {l.shadows} enabled {l.enabled}");
        try
        {
            var asset = HDRenderPipeline.currentAsset;
            var s = asset.currentPlatformRenderPipelineSettings;
            sb.AppendLine($"HDRP: volumetrics {s.supportVolumetrics}, volumetric clouds {s.supportVolumetricClouds}, ssao {s.supportSSAO}, ssr {s.supportSSR}, ssgi {s.supportSSGI}, screen space shadows {s.hdShadowInitParams.supportScreenSpaceShadows}, filtering {s.hdShadowInitParams.shadowFilteringQuality}, directional atlas {s.hdShadowInitParams.directionalShadowsDepthBits} bits, cookie atlas {s.lightLoopSettings.cookieAtlasSize}, light layers {s.supportLightLayers}, decals {s.supportDecals}");
            var d = HDRenderPipelineGlobalSettings.instance.GetDefaultFrameSettings(FrameSettingsRenderType.Camera);
            sb.AppendLine($"  frame (default): contact shadows {d.IsEnabled(FrameSettingsField.ContactShadows)} ssao {d.IsEnabled(FrameSettingsField.SSAO)} ssr {d.IsEnabled(FrameSettingsField.SSR)} shadows {d.IsEnabled(FrameSettingsField.ShadowMaps)} screen space shadows {d.IsEnabled(FrameSettingsField.ScreenSpaceShadows)} micro shadows? bloom {d.IsEnabled(FrameSettingsField.Bloom)} sss {d.IsEnabled(FrameSettingsField.SubsurfaceScattering)}");
            foreach (var l in Object.FindObjectsOfType<Light>())
            {
                if (l.type != LightType.Directional) continue;
                var hd = l.GetComponent<HDAdditionalLightData>();
                if (hd == null) continue;
                sb.AppendLine($"  sun '{l.name}': angular {hd.angularDiameter} contact {hd.useContactShadow.@override}/{hd.useContactShadow.useOverride} res {hd.shadowResolution.@override}/{hd.shadowResolution.level}/{hd.shadowResolution.useOverride} dimmer {hd.shadowDimmer} tint {hd.shadowTint} cookie {(hd.surfaceTexture != null || l.cookie != null)} pos {l.transform.position} rot {l.transform.eulerAngles}");
            }
            var stack = VolumeManager.instance.stack;
            var ao = stack.GetComponent<AmbientOcclusion>();
            if (ao != null) sb.AppendLine($"  AO: intensity {ao.intensity.value} direct {ao.directLightingStrength.value} radius {ao.radius.value} quality {ao.quality.value} full {ao.fullResolution} temporal {ao.temporalAccumulation.value}");
            var sh = stack.GetComponent<HDShadowSettings>();
            if (sh != null) sb.AppendLine($"  shadows: max distance {sh.maxShadowDistance.value} cascades {sh.cascadeShadowSplitCount.value} split {sh.cascadeShadowSplit0.value}/{sh.cascadeShadowSplit1.value}/{sh.cascadeShadowSplit2.value} border {sh.cascadeShadowBorder0.value}");
            var cs = stack.GetComponent<ContactShadows>();
            if (cs != null) sb.AppendLine($"  contact shadows: enable {cs.enable.value} length {cs.length.value} distance {cs.distanceScaleFactor.value} max {cs.maxDistance.value} opacity {cs.opacity.value}");
            var ms = stack.GetComponent<MicroShadowing>();
            if (ms != null) sb.AppendLine($"  micro shadows: enable {ms.enable.value} opacity {ms.opacity.value}");
            var gs = stack.GetComponent<GradientSky>();
            if (gs != null) sb.AppendLine($"  sky: top {gs.top.value} middle {gs.middle.value} bottom {gs.bottom.value} diffusion {gs.gradientDiffusion.value} exposure {gs.exposure.value} multiplier {gs.multiplier.value} update {gs.updateMode.value}");
            var ve = stack.GetComponent<VisualEnvironment>();
            if (ve != null) sb.AppendLine($"  visual environment: sky {ve.skyType.value} ambient {ve.skyAmbientMode.value}");
        }
        catch (Exception e) { sb.AppendLine("HDRP settings: " + e.Message); }
        Directory.CreateDirectory(Dir);
        File.WriteAllText(Path.Combine(Dir, "env.txt"), sb.ToString());
        Plugin.L.LogInfo("Environment written.");
    }

    // Materials and shaders the game has loaded (to find a transparent one), the sea's material, the villagers' animators
    // and what they carry, and the camera's limits.
    static void Probe()
    {
        var sb = new StringBuilder();
        sb.AppendLine("== shaders");
        foreach (var sh in Resources.FindObjectsOfTypeAll<Shader>()) sb.AppendLine($"  {sh.name} queue {sh.renderQueue}");
        sb.AppendLine("== materials");
        foreach (var m in Resources.FindObjectsOfTypeAll<Material>())
        {
            if (m == null || m.shader == null) continue;
            string surface = m.HasProperty("_SurfaceType") ? m.GetFloat("_SurfaceType").ToString(Inv) : "-";
            sb.AppendLine($"  '{m.name}' shader '{m.shader.name}' queue {m.renderQueue} surface {surface}");
        }
        sb.AppendLine("== renderers with water/sea/ocean materials");
        foreach (var r in Object.FindObjectsOfType<Renderer>())
        {
            var m = r.sharedMaterial;
            if (m == null) continue;
            string n = (m.name + " " + r.name).ToLowerInvariant();
            if (!n.Contains("water") && !n.Contains("sea") && !n.Contains("ocean") && !n.Contains("wave")) continue;
            sb.AppendLine($"  renderer '{r.name}' material '{m.name}' shader '{m.shader?.name}' bounds {r.bounds.center} {r.bounds.size}");
            var sh = m.shader;
            for (int i = 0; sh != null && i < sh.GetPropertyCount(); i++)
            {
                string pn = sh.GetPropertyName(i);
                var pt = sh.GetPropertyType(i);
                string val = pt switch
                {
                    UnityEngine.Rendering.ShaderPropertyType.Float or UnityEngine.Rendering.ShaderPropertyType.Range => m.GetFloat(pn).ToString(Inv),
                    UnityEngine.Rendering.ShaderPropertyType.Color => m.GetColor(pn).ToString(),
                    UnityEngine.Rendering.ShaderPropertyType.Vector => m.GetVector(pn).ToString(),
                    _ => m.GetTexture(pn)?.name ?? "null",
                };
                if (pn.StartsWith("_") && (pn.Contains("Wave") || pn.Contains("wave") || pn.Contains("Foam") || pn.Contains("Speed") || pn.Contains("Height") || pn.Contains("Amp") || pn.Contains("Freq") || pn.Contains("Normal") || pn.Contains("Color") || pn.Contains("Scale") || pn.Contains("Choppy") || pn.Contains("Steep")))
                    sb.AppendLine($"    {pn} ({pt}) = {val}");
            }
        }
        sb.AppendLine("== villagers");
        var seen = new System.Collections.Generic.HashSet<string>();
        foreach (var iv in Object.FindObjectsOfType<DiceKingdoms.Interface.InhabitantVisual>())
        {
            string key = iv.name;
            if (!seen.Add(key)) continue;
            sb.AppendLine($"  '{iv.name}' at {iv.transform.position} walk {iv.walkSpeed} run {iv.runSpeed}");
            foreach (var t in iv.GetComponentsInChildren<Transform>(true))
            {
                var comps = string.Join(",", t.GetComponents<Component>().Select(c => c.GetIl2CppType().Name));
                sb.AppendLine($"    {t.name} [{comps}]");
            }
            var an = iv.animator;
            if (an != null && an.runtimeAnimatorController != null)
            {
                sb.AppendLine($"    controller '{an.runtimeAnimatorController.name}' clips: {string.Join(", ", an.runtimeAnimatorController.animationClips.Select(c => c.name + " " + c.length.ToString("0.00", Inv)))}");
                foreach (var p in an.parameters) sb.AppendLine($"    parameter {p.name} {p.type}");
            }
            foreach (var r in iv.GetComponentsInChildren<Renderer>(true))
                sb.AppendLine($"    renderer '{r.name}' {r.GetIl2CppType().Name} material '{r.sharedMaterial?.name}'");
        }
        Directory.CreateDirectory(Dir);
        File.WriteAllText(Path.Combine(Dir, "probe.txt"), sb.ToString());
        Plugin.L.LogInfo("Probe written.");
    }

    // The game's clouds, the sea, the lights, the villagers and the interface state, for the storm and the night.
    static void Probe2()
    {
        var sb = new StringBuilder();
        var cl = Object.FindObjectOfType<DiceKingdoms.Environment.Clouds>();
        if (cl != null)
        {
            object box = cl.parameters;
            foreach (var f in box.GetType().GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance))
                sb.AppendLine($"clouds.{f.Name} = {f.GetValue(box)}");
            foreach (var pr in box.GetType().GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance))
                try { sb.AppendLine($"clouds.{pr.Name} = {pr.GetValue(box)}"); } catch (Exception) { }
            var m = cl.cloudMesh;
            sb.AppendLine($"cloud mesh '{m?.name}' bounds {m?.bounds.center} {m?.bounds.size} verts {m?.vertexCount}; material '{cl.material?.name}' shader '{cl.material?.shader?.name}' count {cl.matricesCount}");
            var sh = cl.material?.shader;
            for (int i = 0; sh != null && i < sh.GetPropertyCount(); i++) sb.AppendLine($"  cloud prop {sh.GetPropertyName(i)} {sh.GetPropertyType(i)}");
            var mb = cl.matricesBuffer;
            for (int i = 0; mb != null && i < Math.Min(6, cl.matricesCount); i++) sb.AppendLine($"  instance {i}: {mb[i]}");
        }
        foreach (var r in Object.FindObjectsOfType<Renderer>())
        {
            var m = r.sharedMaterial;
            if (m == null || m.shader == null || !m.shader.name.Contains("Water")) continue;
            sb.AppendLine($"WATER renderer '{r.name}' path {Where(r.transform)} material '{m.name}' bounds {r.bounds.center} {r.bounds.size}");
            var sh = m.shader;
            for (int i = 0; i < sh.GetPropertyCount(); i++)
            {
                string pn = sh.GetPropertyName(i); var pt = sh.GetPropertyType(i);
                string val = pt switch
                {
                    UnityEngine.Rendering.ShaderPropertyType.Float or UnityEngine.Rendering.ShaderPropertyType.Range => m.GetFloat(pn).ToString(Inv),
                    UnityEngine.Rendering.ShaderPropertyType.Color => m.GetColor(pn).ToString(),
                    UnityEngine.Rendering.ShaderPropertyType.Vector => m.GetVector(pn).ToString(),
                    _ => m.GetTexture(pn)?.name ?? "null",
                };
                sb.AppendLine($"    {pn} ({pt}) = {val}");
            }
        }
        sb.AppendLine("== lights");
        foreach (var l in Object.FindObjectsOfType<Light>())
        {
            var hd = l.GetComponent<UnityEngine.Rendering.HighDefinition.HDAdditionalLightData>();
            sb.AppendLine($"  light '{l.name}' path {Where(l.transform)} type {l.type} enabled {l.enabled} intensity {hd?.intensity} range {hd?.range} colour {l.color} vol {hd?.volumetricDimmer} shadows {l.shadows}");
        }
        sb.AppendLine("== particle systems");
        foreach (var ps in Object.FindObjectsOfType<ParticleSystem>()) sb.AppendLine($"  ps '{ps.name}' path {Where(ps.transform)} playing {ps.isPlaying} count {ps.particleCount}");
        sb.AppendLine("== emissive renderers");
        int shown = 0;
        foreach (var r in Object.FindObjectsOfType<MeshRenderer>())
        {
            var m = r.sharedMaterial;
            if (m == null || !m.HasProperty("_EmissionFactor")) continue;
            float ef = m.GetFloat("_EmissionFactor");
            if (ef <= 0.001f || shown++ > 40) continue;
            sb.AppendLine($"  '{r.name}' path {Where(r.transform)} material '{m.name}' emission {ef} tint {m.GetColor("_EmissionTint")}");
        }
        Directory.CreateDirectory(Dir);
        File.WriteAllText(Path.Combine(Dir, "probe2.txt"), sb.ToString());
        Plugin.L.LogInfo("Probe 2 written.");
    }

    static void Props(StringBuilder sb, Material m)
    {
        var sh = m?.shader;
        sb.AppendLine($"material '{m?.name}' shader '{sh?.name}' queue {m?.renderQueue} keywords {string.Join(" ", m?.shaderKeywords ?? new string[0])}");
        for (int i = 0; sh != null && i < sh.GetPropertyCount(); i++)
        {
            string pn = sh.GetPropertyName(i); var pt = sh.GetPropertyType(i);
            string val = pt switch
            {
                UnityEngine.Rendering.ShaderPropertyType.Float or UnityEngine.Rendering.ShaderPropertyType.Range => m.GetFloat(pn).ToString(Inv),
                UnityEngine.Rendering.ShaderPropertyType.Color => m.GetColor(pn).ToString(),
                UnityEngine.Rendering.ShaderPropertyType.Vector => m.GetVector(pn).ToString(),
                _ => m.GetTexture(pn)?.name ?? "null",
            };
            sb.AppendLine($"    {pn} ({pt}) = {val}");
        }
    }

    static void WaterInfo()
    {
        var sb = new StringBuilder();
        foreach (var r in Object.FindObjectsOfType<MeshRenderer>())
        {
            var m = r.sharedMaterial;
            if (m == null || m.shader == null) continue;
            string sn = m.shader.name;
            if (sn.Contains("Water"))
            {
                var mf = r.GetComponent<MeshFilter>();
                var mesh = mf?.sharedMesh;
                var t = r.transform;
                sb.AppendLine($"water '{r.name}' pos {t.position} rot {t.eulerAngles} scale {t.lossyScale} mesh '{mesh?.name}' verts {mesh?.vertexCount} local bounds {mesh?.bounds.center} {mesh?.bounds.size} readable {mesh?.isReadable}");
                if (mesh != null && mesh.isReadable)
                {
                    var v = mesh.vertices; var uv = mesh.uv;
                    for (int i = 0; i < Math.Min(6, v.Length); i++) sb.AppendLine($"  v{i} {v[i]} uv {(uv.Length > i ? uv[i].ToString() : "-")}");
                    sb.AppendLine($"  colours {mesh.colors.Length} uv2 {mesh.uv2.Length}");
                }
            }
        }
        foreach (var m in Resources.FindObjectsOfTypeAll<Material>())
            if (m != null && (m.name == "Silhouette Object" || m.name == "Windy-Trees")) Props(sb, m);
        Directory.CreateDirectory(Dir);
        File.WriteAllText(Path.Combine(Dir, "water.txt"), sb.ToString());
    }

    // Test cards of glassy water in three ways, in a row at the view's centre, to see which the game can draw.
    static readonly System.Collections.Generic.List<GameObject> _glass = new();
    static void Glass()
    {
        foreach (var g in _glass) if (g != null) Object.Destroy(g);
        _glass.Clear();
        var at = View.Focus;
        Ground.Height(at, out float gy, out _);
        // The legacy particle shader the game keeps for its ripples: see-through in HDRP if its unlit pass is drawn.
        var sh = Shader.Find("Legacy Shaders/Particles/Alpha Blended Premultiply");
        if (sh == null) { Plugin.L.LogInfo("Glass test: no legacy particle shader."); return; }
        float[] alphas = { 0.25f, 0.5f, 0.8f };
        for (int i = 0; i < alphas.Length; i++)
        {
            var go = GameObject.CreatePrimitive(PrimitiveType.Cube);
            Object.Destroy(go.GetComponent<Collider>());
            go.name = "dice-weather-glass-" + i;
            go.transform.position = new Vector3(at.x - 3f + i * 3f, gy + 1.5f, at.z);
            go.transform.localScale = new Vector3(1.6f, 2.4f, 1.6f);
            var mf = go.GetComponent<MeshFilter>();
            var mesh = Object.Instantiate(mf.sharedMesh);
            var cols = new Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppStructArray<Color>(mesh.vertexCount);
            float al = alphas[i];
            for (int k = 0; k < cols.Length; k++) cols[k] = new Color(0.85f * al, 0.88f * al, 0.95f * al, al);
            mesh.colors = cols;
            mf.sharedMesh = mesh;
            var m = new Material(sh);
            m.SetTexture("_MainTex", Bits.White());
            go.GetComponent<MeshRenderer>().sharedMaterial = m;
            _glass.Add(go);
        }
        Plugin.L.LogInfo($"Glass test: legacy particle cubes at {at}, queue {new Material(sh).renderQueue}, passes {new Material(sh).passCount}.");
    }

    static string Where(Transform t)
    {
        var parts = new System.Collections.Generic.List<string>();
        for (int i = 0; t != null && i < 6; i++, t = t.parent) parts.Insert(0, t.name);
        return string.Join("/", parts);
    }

    static void Profile(StringBuilder sb, string what, Volume v)
    {
        if (v == null) { sb.AppendLine($"  {what}: none"); return; }
        var p = v.sharedProfile;
        sb.AppendLine($"  {what}: profile '{p?.name}'");
        if (p == null) return;
        foreach (var c in p.components) sb.AppendLine($"    {c.GetIl2CppType().Name} active {c.active}");
    }
}
