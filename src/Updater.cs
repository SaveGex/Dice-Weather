using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Tasks;
using BepInEx.Unity.IL2CPP;
using DiceKingdoms.Interface;
using DiceKingdoms.Meta;
using HarmonyLib;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using Core = DiceModders.ModCore.ModCore;
using Version = System.Version;

namespace Weather;

// Looks for a newer version in the mod's own repository when the game starts and puts it in place for the next start.
// Only this one file is ever replaced, and only by the file whose checksum the repository names. Copies installed by a
// mod manager are left alone: the manager updates them itself.
internal static class Updater
{
    const string Source = "https://raw.githubusercontent.com/SaveGex/Dice-Weather/main/release/";
    const string FileName = "DiceWeather.dll";
    const int MaxSize = 5_000_000;

    public static string NewVersion { get; private set; } = "";
    static volatile bool _ready;
    static bool _shown;

    public static void Start(bool enabled)
    {
        string file = IL2CPPChainloader.Instance.Plugins.TryGetValue(Plugin.Id, out var info) ? info.Location : null;
        if (string.IsNullOrEmpty(file) || !File.Exists(file)) return;
        try { File.Delete(file + ".old"); } catch (Exception) { /* still in use, next time */ }
        if (!enabled) return;
        if (File.Exists(Path.Combine(Path.GetDirectoryName(file), "manifest.json"))) { Plugin.L.LogInfo("Installed by a mod manager, which also updates it."); return; }
        var current = Version.Parse(Plugin.Number);
        Task.Run(async () =>
        {
            try { await Look(file, current); }
            catch (Exception e) { Plugin.L.LogInfo("No update check this time: " + e.Message); } // offline is fine
        });
    }

    static async Task Look(string file, Version current)
    {
        // Started without Steam, the game closes at once and Steam opens it again: leave the files alone until that is over.
        await Task.Delay(5000);
        using var web = new HttpClient { Timeout = TimeSpan.FromSeconds(20), MaxResponseContentBufferSize = MaxSize };
        web.DefaultRequestHeaders.UserAgent.ParseAdd("DiceWeather-updater");
        using var list = JsonDocument.Parse(await web.GetStringAsync(Source + "version.json"));
        var newest = Version.Parse(list.RootElement.GetProperty("version").GetString());
        string sum = list.RootElement.GetProperty("sha256").GetString();
        if (newest <= current) { Plugin.L.LogInfo($"Version {current} is the newest."); return; }

        byte[] data = await web.GetByteArrayAsync(Source + FileName);
        using var sha = SHA256.Create();
        if (!string.Equals(Convert.ToHexString(sha.ComputeHash(data)), sum, StringComparison.OrdinalIgnoreCase)) { Plugin.L.LogWarning("The new version did not arrive whole, the old one stays."); return; }

        string fresh = file + ".new", old = file + ".old";
        await File.WriteAllBytesAsync(fresh, data);
        var name = AssemblyName.GetAssemblyName(fresh);
        if (name.Name != "DiceWeather" || name.Version.Major != newest.Major || name.Version.Minor != newest.Minor || name.Version.Build != newest.Build)
        {
            File.Delete(fresh);
            Plugin.L.LogWarning("The downloaded file is not the announced version, the old one stays.");
            return;
        }
        // Windows lets a loaded file be renamed, but not overwritten.
        File.Move(file, old, true);
        try { File.Move(fresh, file); }
        catch { File.Move(old, file); throw; }
        NewVersion = newest.ToString();
        _ready = true;
        Plugin.L.LogInfo($"Version {newest} is in place of {current}. Restart the game to use it.");
    }

    // From the game's own thread: tells the player once, in the main menu.
    public static void Frame()
    {
        if (!_ready || _shown || UnityEngine.Time.frameCount % 30 != 0) return;
        var menu = UnityEngine.Object.FindObjectOfType<MainMenu>();
        if (menu == null || menu.errorPopup == null) return;
        _shown = true;
        menu.errorPopup.Open(Text("weather.update.title"), Text("weather.update.details"));
    }

    static StructuredText Text(string key)
    {
        var part = new ITextElement.Localized { key = key, arguments = new Il2CppReferenceArray<ITextElement>(0) };
        return new StructuredText(new Il2CppReferenceArray<ITextElement>(new[] { new ITextElement(part.Pointer) }));
    }
}

[HarmonyPatch(typeof(ITextElement.Localized), nameof(ITextElement.Localized.Render), MethodType.Getter)]
static class WeatherTextHook
{
    static readonly Dictionary<string, (string uk, string en)> Texts = new()
    {
        ["weather.update.title"] = ("Погоду оновлено", "Weather updated"),
        ["weather.update.details"] = ("Завантажено версію {version}.\nПерезапустіть гру.", "Version {version} is downloaded.\nPlease restart the game."),
    };

    static bool Prefix(ITextElement.Localized __instance, ref string __result)
    {
        try
        {
            string key = __instance.key;
            if (key == null || !key.StartsWith("weather.", StringComparison.Ordinal) || !Texts.TryGetValue(key, out var text)) return true;
            string language = Core.Texts.Language ?? "";
            __result = (language.StartsWith("uk", StringComparison.OrdinalIgnoreCase) ? text.uk : text.en).Replace("{version}", Updater.NewVersion);
            return false;
        }
        catch (Exception e) { Plugin.Report("text", e); return true; }
    }
}
