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
                        if (a.Length > 0) Storm.FlashLumens = float.Parse(a[0], Inv);
                        Storm.TestBolt(View.Focus);
                        break;
                    case "twister": Twister.Test(View.Focus, a.Length > 0 && a[0] == "sea"); break;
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
            sb.AppendLine($"HDRP: volumetrics {s.supportVolumetrics}, volumetric clouds {s.supportVolumetricClouds}, ssao {s.supportSSAO}");
        }
        catch (Exception e) { sb.AppendLine("HDRP settings: " + e.Message); }
        Directory.CreateDirectory(Dir);
        File.WriteAllText(Path.Combine(Dir, "env.txt"), sb.ToString());
        Plugin.L.LogInfo("Environment written.");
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
