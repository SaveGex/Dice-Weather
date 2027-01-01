using System;
using System.Collections.Generic;
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.Runtime;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.HighDefinition;
using Object = UnityEngine.Object;

namespace Weather;

// Fog: a low haze over the whole map (HDRP's own fog, through a volume of ours on top of the game's), and banks of
// thicker fog that drift with the wind and roll over parts of the map, so an island may lie half hidden for a while.
// The banks are a sheet lying on the sea and the low ground (see Mist), the same from close in or from high up; at
// night a thinner one is the mist the lights glow in. How thick it may get is capped by FogMaxDensity in the config.
internal static class Haze
{
    public static float Amount { get; private set; }
    static GameObject _go;
    static Volume _volume;
    static Fog _fog;
    static LiftGammaGain _gain;
    static float _gloom, _flash;
    static bool _low;
    // A strike this strong (0..1) somewhere near the view.
    public static void Flash(float level) { if (Plugin.Clouds.Value) _flash = Mathf.Max(_flash, Mathf.Clamp01(level)); }
    public static float Gloom => _gloom;
    public static float FlashLevel => _flash;
    static readonly List<(Mist.Part Part, float Size)> Banks = new();
    static readonly List<Mist.Part> Now = new();
    static int _bankRound = -1;
    // The game draws no volumetric fog; while the fog is on, the camera is allowed to.
    static bool _camChanged;
    public static float TestMfp = -1f, TestHeight = -1f, TestBank = -1f;
    public static bool VolumetricsOn => _camChanged;

    static void Volumetrics(bool on)
    {
        if (on == _camChanged) return;
        if (!CameraBits.Want(FrameSettingsField.Volumetrics, on)) return;
        _camChanged = on;
        Plugin.L.LogInfo($"Volumetric fog {(on ? "on" : "off")} for the camera.");
    }

    static void Make()
    {
        _go = new GameObject("dice-weather-fog");
        Object.DontDestroyOnLoad(_go);
        _volume = _go.AddComponent<Volume>();
        var profile = ScriptableObject.CreateInstance(Il2CppType.Of<VolumeProfile>()).Cast<VolumeProfile>();
        profile.name = "dice-weather-fog";
        _fog = profile.Add(Il2CppType.Of<Fog>(), true).Cast<Fog>();
        _fog.enabled.value = true;
        _fog.enableVolumetricFog.value = true;
        _fog.meanFreePath.value = 18f;
        _fog.baseHeight.value = 0f;
        _fog.maximumHeight.value = 6f;
        _fog.albedo.value = new Color(0.93f, 0.95f, 0.98f);
        _fog.anisotropy.value = 0.35f;
        _fog.globalLightProbeDimmer.value = 1f;
        // A storm darkens the picture after the game's exposure (which would brighten a dimmed sun right back).
        _gain = profile.Add(Il2CppType.Of<LiftGammaGain>(), true).Cast<LiftGammaGain>();
        _gain.lift.overrideState = false;
        _gain.gamma.overrideState = false;
        _gain.gain.value = new Vector4(1f, 1f, 1f, 0f);
        _volume.isGlobal = true;
        _volume.priority = 60f;
        _volume.weight = 0f;
        _volume.sharedProfile = profile;
    }

    // Test knobs of the old volumetric banks (kept so the test commands still parse).
    public static TextureFormat MaskFormat = TextureFormat.RGBA32;
    public static bool MaskMips;
    public static int MaskSize = 32;
    public static void RemakeMask() => Plugin.L.LogInfo("Fog banks are a sheet now: no mask to make.");

    // The banks of this round: a few, spread over the map, always the same for the same map and round. A bank is a
    // cluster of soft ovals, turned this way and that and overlapping, so its outline is ragged.
    static void PlaceBanks()
    {
        _bankRound = Sky.Round;
        Banks.Clear();
        var rng = Sky.RandomFor(Sky.Round, 2);
        int count = 5 + rng.Next(4);
        for (int i = 0; i < count; i++)
        {
            float a = (float)rng.NextDouble() * Mathf.PI * 2f, d = Mathf.Sqrt((float)rng.NextDouble()) * Sky.MapRadius * 0.8f;
            var centre = Sky.MapCentre + new Vector3(Mathf.Cos(a) * d, 0f, Mathf.Sin(a) * d);
            float size = 18f + (float)rng.NextDouble() * 22f;
            int parts = 3 + rng.Next(3);
            for (int k = 0; k < parts; k++)
            {
                var off = new Vector3(((float)rng.NextDouble() - 0.5f) * size * 0.8f, 0f, ((float)rng.NextDouble() - 0.5f) * size * 0.8f);
                float w = size * (0.35f + 0.35f * (float)rng.NextDouble()), l = size * (0.45f + 0.45f * (float)rng.NextDouble());
                float turn = (float)rng.NextDouble() * Mathf.PI;
                rng.NextDouble();
                var part = new Mist.Part { At = centre + off, A = w * 0.62f, B = l * 0.62f, Cos = Mathf.Cos(turn), Sin = Mathf.Sin(turn) };
                Banks.Add((part, Mathf.Max(w, l)));
            }
        }
    }

    public static void Frame(float dt, float t)
    {
        float want = Mathf.Max(Plugin.Fog.Value ? Sky.FogLevel * Plugin.FogMax.Value : 0f, Night.MistAmount);
        Amount = Mathf.MoveTowards(Amount, want, dt * 0.05f);
        float gloom = Plugin.Clouds.Value ? Mathf.Clamp01(Sky.StormLevel * 0.42f + Sky.RainLevel * 0.12f + Sky.CloudLevel * 0.06f) : 0f;
        // The gloom is under the storm: with the camera up among the cloud tops, in the sun, much less of it.
        var camNow = View.Cam;
        float camY = camNow != null ? ((Vector3)camNow.transform.position).y : 40f;
        gloom *= 1f - 0.7f * Mathf.Clamp01((camY - Thunder.CloudBase + 6f) / 30f);
        _gloom = Mathf.MoveTowards(_gloom, gloom, dt * 0.04f);
        bool banks = Sky.Kind == Kind.Fog && Amount > 0.001f || TestBank > 0f;
        // The sheet: the banks of a foggy round, or at night a thin mist over the low ground.
        float sheet = Mathf.Max(banks ? (TestBank > 0f ? Mathf.Max(Amount, TestBank) : Amount) : 0f, Night.MistAmount * 1.2f);
        // Volumetric fog (a couple of milliseconds) only for the glow of the lights in the night mist, and only from
        // close in: HDRP works it out in slices at growing distances from the camera, and a thin layer of it seen from
        // higher up shows each slice as a ring round the camera. From there the sheet alone is the mist.
        bool vol = Night.WantsMist;
        // A lightning flash nearby lights up the whole picture for a moment, flickering, even when the bolt itself is
        // off the screen.
        _flash = Mathf.Max(0f, _flash - Time.deltaTime * 3.2f);
        if (Amount <= 0.001f && _gloom <= 0.001f && TestMfp < 0f && !vol && !Day.Toning && _flash <= 0f && sheet <= 0.002f)
        {
            if (_volume != null) _volume.weight = 0f;
            HideBanks();
            Volumetrics(false);
            return;
        }
        if (_go == null) Make();
        // Full weight (a weight blends our numbers with the game's, and its fog is 10 000 units thin): the strength is
        // in the numbers.
        _volume.weight = 1f;
        // The plain fog only greys the distance a little (the sheet is the fog one sees).
        _fog.meanFreePath.value = TestMfp > 0f ? TestMfp : 1f / Mathf.Lerp(1f / 2000f, 1f / 30f, Amount);
        _fog.maximumHeight.value = TestHeight > 0f ? TestHeight : Mathf.Lerp(2f, 6f, Amount) * (1f - 0.35f * Night.Level);
        // Volumetric fog is only worked out this far from the camera: far enough to reach past the islands in view.
        var cam = View.Cam;
        float reach = cam != null ? ((Vector3)cam.transform.position - View.Focus).magnitude : 80f;
        _fog.depthExtent.value = Mathf.Clamp(reach * 1.6f, 64f, 600f);
        // Close in only (see above); from higher up no lamp's glow in the mist could be seen anyway.
        _low = _low ? camY < 34f : camY < 28f;
        var tone = Day.Tone();
        float flash = _flash > 0f ? _flash * (0.6f + 0.4f * Mathf.Sin(Time.time * 47f)) * (_flash > 0.75f || _flash < 0.45f ? 1f : 0.35f) : 0f;
        _gain.gain.value = new Vector4(tone.x * (1f - _gloom * 0.1f), tone.y * (1f - _gloom * 0.05f), tone.z * (1f + _gloom * 0.03f) + flash * 0.06f,
            tone.w - _gloom * (1f + tone.w) + flash * 0.55f);
        Volumetrics(vol && _low);
        Now.Clear();
        if (banks)
        {
            if (_bankRound != Sky.Round || Banks.Count == 0) PlaceBanks();
            var drift = Sky.Drift * (0.35f * (t - Sky.RoundStart)) + _here;
            foreach (var (part, _) in Banks)
            {
                var p = part;
                p.At += drift;
                Now.Add(p);
            }
        }
        Plugin.Try("fog sheet", () => Mist.Frame(t, sheet, Now, banks ? Mist.Film : 0.5f));
    }

    static Vector3 _here;

    static void HideBanks() => Mist.Frame(0f, 0f, Now, 0f);

    public static string Banks_()
    {
        var sb = new System.Text.StringBuilder($"focus {View.Focus.x:0},{View.Focus.z:0} map {Sky.MapCentre.x:0},{Sky.MapCentre.z:0} r {Sky.MapRadius:0}; sheet {Mist.Shown:0.00}; banks:");
        foreach (var p in Now) sb.Append($" {p.At.x:0},{p.At.z:0} {p.A * 2f:0}x{p.B * 2f:0};");
        return sb.ToString();
    }

    public static void NoMask() { }

    // Test: the banks moved so that the first one lies in the middle of the view.
    public static void BankHere()
    {
        if (Banks.Count == 0) return;
        var first = Now.Count > 0 ? Now[0].At - _here : Banks[0].Part.At;
        _here = View.Focus - first;
    }

    public static void Restore()
    {
        Amount = 0f;
        _gloom = 0f;
        Volumetrics(false);
        if (_volume != null) _volume.weight = 0f;
        Banks.Clear();
        Now.Clear();
        _here = Vector3.zero;
        _bankRound = -1;
        Mist.Clear();
    }
}

// Features of the game's camera that the game leaves off and the mod turns on while it needs them (volumetric fog,
// contact shadows): the camera then uses its own frame settings, the game's defaults but for these.
internal static class CameraBits
{
    static readonly FrameSettingsField[] Fields = { FrameSettingsField.Volumetrics, FrameSettingsField.ContactShadows, FrameSettingsField.SSR };
    static readonly HashSet<FrameSettingsField> Wanted = new();
    static HDAdditionalCameraData _hd;
    static bool _wasCustom;
    static uint _frameOffset;

    // False if there is no camera to change yet (asked again later).
    public static bool Want(FrameSettingsField field, bool on)
    {
        var cam = View.Cam;
        var hd = cam != null ? cam.GetComponent<HDAdditionalCameraData>() : null;
        if (hd == null) return false;
        if (_hd == null || _hd.Pointer != hd.Pointer) { _hd = hd; _wasCustom = hd.customRenderingSettings; }
        if (on) Wanted.Add(field); else Wanted.Remove(field);
        Apply();
        return true;
    }

    public static bool Has(FrameSettingsField field) => Wanted.Contains(field);

    // The camera's own frame settings begin with their bits (two 64-bit words, one bit per feature). Through the
    // interop a changed copy does not reach the camera, so the bits are set in the camera's memory itself.
    static unsafe void Apply()
    {
        var hd = _hd;
        var mask = hd.renderingPathCustomFrameSettingsOverrideMask;
        var bits = mask.mask;
        foreach (var f in Fields) bits[(uint)f] = Wanted.Contains(f);
        mask.mask = bits;
        hd.renderingPathCustomFrameSettingsOverrideMask = mask;
        if (_frameOffset == 0)
        {
            var field = IL2CPP.GetIl2CppField(Il2CppClassPointerStore<HDAdditionalCameraData>.NativeClassPtr, "m_RenderingPathCustomFrameSettings");
            uint inCamera = IL2CPP.il2cpp_field_get_offset(field);
            var bitsField = IL2CPP.GetIl2CppField(Il2CppClassPointerStore<FrameSettings>.NativeClassPtr, "bitDatas");
            uint inFrame = IL2CPP.il2cpp_field_get_offset(bitsField);
            // A struct's field offsets count the header a boxed copy would have.
            _frameOffset = inCamera + inFrame - (uint)(2 * IntPtr.Size);
        }
        hd.customRenderingSettings = Wanted.Count > 0 || _wasCustom;
        ulong* words = (ulong*)(hd.Pointer + (int)_frameOffset);
        foreach (var f in Fields)
        {
            int bit = (int)f;
            ulong flag = 1UL << (bit & 63);
            if (Wanted.Contains(f)) words[bit >> 6] |= flag; else words[bit >> 6] &= ~flag;
        }
        var now = hd.renderingPathCustomFrameSettings;
        Plugin.L.LogInfo($"Camera frame settings: volumetrics {now.IsEnabled(FrameSettingsField.Volumetrics)}, contact shadows {now.IsEnabled(FrameSettingsField.ContactShadows)}, custom {hd.customRenderingSettings}.");
    }
}
