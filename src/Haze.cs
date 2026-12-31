using System;
using System.Collections.Generic;
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.Runtime;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.HighDefinition;
using Object = UnityEngine.Object;

namespace Weather;

// Fog: a low volumetric haze over the whole map (HDRP's own fog, through a volume of ours on top of the game's), and
// banks of thicker fog that drift with the wind and roll over parts of the map, so an island may lie half hidden for a
// while. How thick it may get is capped by FogMaxDensity in the config.
internal static class Haze
{
    public static float Amount { get; private set; }
    static GameObject _go;
    static Volume _volume;
    static Fog _fog;
    static LiftGammaGain _gain;
    static float _gloom, _flash;
    static bool _high;
    // A strike this strong (0..1) somewhere near the view.
    public static void Flash(float level) { if (Plugin.Clouds.Value) _flash = Mathf.Max(_flash, Mathf.Clamp01(level)); }
    public static float Gloom => _gloom;
    static readonly List<(LocalVolumetricFog Fog, Vector3 Start, float Size)> Banks = new();
    static Texture3D _mask;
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

    // A soft lumpy cloud of fog in a 32x32x32 texture (what HDRP's local fog takes), fading out toward its edges.
    public static TextureFormat MaskFormat = TextureFormat.RGBA32;
    public static bool MaskMips;
    public static int MaskSize = 32;

    public static void RemakeMask()
    {
        if (_mask != null) Object.Destroy(_mask);
        _mask = null;
        var m = Mask();
        foreach (var (fog, _, _) in Banks)
        {
            if (fog == null) continue;
            fog.gameObject.SetActive(false);
            var p = fog.parameters;
            p.volumeMask = m;
            fog.parameters = p;
            fog.gameObject.SetActive(true);
        }
        Plugin.L.LogInfo($"Fog mask {MaskFormat} {MaskSize} mips {MaskMips}: graphics format {m.graphicsFormat}.");
    }

    static Texture3D Mask()
    {
        if (_mask != null) return _mask;
        int n = MaskSize;
        var px = new Color[n * n * n];
        for (int z = 0; z < n; z++)
            for (int y = 0; y < n; y++)
                for (int x = 0; x < n; x++)
                {
                    float fx = x / (float)n, fy = y / (float)n, fz = z / (float)n;
                    float v = Noise.Perlin(fx * 4f + fy * 1.3f, fz * 4f) * 0.6f + Noise.Perlin(fx * 9f + 3.1f, fz * 9f + fy * 2.7f) * 0.4f;
                    float edge = Mathf.Clamp01(Mathf.Min(Mathf.Min(fx, 1f - fx), Mathf.Min(fz, 1f - fz)) * 4f);
                    float low = Mathf.Clamp01(1.2f - fy * 1.4f);          // thicker near the ground
                    float d = Mathf.Clamp01((v - 0.35f) * 2.2f) * edge * low;
                    px[(z * n + y) * n + x] = new Color(1f, 1f, 1f, d);   // white: the colour tints the fog, the alpha is its density
                }
        _mask = new Texture3D(n, n, n, MaskFormat, MaskMips) { wrapMode = TextureWrapMode.Repeat, name = "dice-weather-fog-mask" };
        _mask.hideFlags = HideFlags.HideAndDontSave;
        _mask.SetPixels(px);
        _mask.Apply(MaskMips);
        return _mask;
    }

    // The banks of this round: a few, spread over the map, always the same for the same map and round. A bank is a
    // cluster of soft boxes of fog, turned this way and that and overlapping, so its outline is ragged. (A density mask
    // texture would do it in one box, but this HDRP leaves masks out unless they are in one exact format.)
    static void PlaceBanks()
    {
        _bankRound = Sky.Round;
        foreach (var b in Banks) if (b.Fog != null) Object.Destroy(b.Fog.gameObject);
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
                float h = 2.6f + (float)rng.NextDouble() * 1.4f;
                var go = new GameObject("dice-weather-fog-bank");
                go.SetActive(false);
                Object.DontDestroyOnLoad(go);
                var at = centre + off + new Vector3(0f, h * 0.5f - 0.2f, 0f);
                go.transform.position = at;
                go.transform.rotation = Quaternion.AngleAxis((float)rng.NextDouble() * 180f, Vector3.up);
                var lf = go.AddComponent<LocalVolumetricFog>();
                var p = lf.parameters;
                p.albedo = new Color(0.94f, 0.96f, 0.99f);
                p.meanFreePath = 9999f;
                p.size = new Vector3(w, h, l);
                p.volumeMask = null;
                // Soft all round: thin at the edges, thinning upward, flat on the ground.
                p.positiveFade = new Vector3(0.45f, 0.7f, 0.45f);
                p.negativeFade = new Vector3(0.45f, 0.05f, 0.45f);
                p.invertFade = false;
                p.distanceFadeStart = 9000f;
                p.distanceFadeEnd = 10000f;
                lf.parameters = p;
                go.SetActive(true);
                Banks.Add((lf, at, Mathf.Max(w, l)));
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
        // Volumetric fog (a couple of milliseconds) only when something needs it: fog banks, the curtains of rain under
        // storms, a twister's murk, the night mist that the lights glow in.
        bool vol = banks || Thunder.NeedVolumetrics || Night.WantsMist;
        // A lightning flash nearby lights up the whole picture for a moment, flickering, even when the bolt itself is
        // off the screen.
        _flash = Mathf.Max(0f, _flash - Time.deltaTime * 3.2f);
        if (Amount <= 0.001f && _gloom <= 0.001f && TestMfp < 0f && !vol && !Day.Toning && _flash <= 0f)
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
        _fog.meanFreePath.value = TestMfp > 0f ? TestMfp : 1f / Mathf.Lerp(1f / 2000f, 1f / 16f, Amount);
        _fog.maximumHeight.value = TestHeight > 0f ? TestHeight : Mathf.Lerp(2f, 6f, Amount) * (1f - 0.35f * Night.Level);
        // Volumetric fog is only worked out this far from the camera: far enough to reach past the islands in view.
        var cam = View.Cam;
        float reach = cam != null ? ((Vector3)cam.transform.position - View.Focus).magnitude : 80f;
        _fog.depthExtent.value = Mathf.Clamp(reach * 1.6f, 64f, 600f);
        // HDRP works volumetric fog out in slices at growing distances from the camera: a thin layer of it seen from high
        // above shows each slice as a ring round the camera, whatever their number. So from high up (where no lamp's
        // glow in the mist could be seen anyway) only the plain fog is drawn, which has no slices.
        _high = _high ? camY > 42f : camY > 52f;
        var tone = Day.Tone();
        float flash = _flash > 0f ? _flash * (0.6f + 0.4f * Mathf.Sin(Time.time * 47f)) * (_flash > 0.75f || _flash < 0.45f ? 1f : 0.35f) : 0f;
        _gain.gain.value = new Vector4(tone.x * (1f - _gloom * 0.1f), tone.y * (1f - _gloom * 0.05f), tone.z * (1f + _gloom * 0.03f) + flash * 0.06f,
            tone.w - _gloom * (1f + tone.w) + flash * 0.55f);
        Volumetrics(vol && !_high);
        if (!banks) { HideBanks(); return; }
        if (_bankRound != Sky.Round || Banks.Count == 0) PlaceBanks();
        var drift = Sky.Drift * (0.35f * (t - Sky.RoundStart));
        foreach (var (fog, start, size) in Banks)
        {
            if (fog == null) continue;
            if (!fog.gameObject.activeSelf) fog.gameObject.SetActive(true);
            fog.transform.position = start + drift;
            var p = fog.parameters;
            // Mean free path: how far one sees inside the bank.
            p.meanFreePath = TestBank > 0f ? TestBank : 1f / Mathf.Lerp(1f / 300f, 1f / 3f, Amount);
            fog.parameters = p;
        }
    }

    static void HideBanks()
    {
        foreach (var b in Banks) if (b.Fog != null && b.Fog.gameObject.activeSelf) b.Fog.gameObject.SetActive(false);
    }

    public static string Banks_()
    {
        var sb = new System.Text.StringBuilder($"focus {View.Focus.x:0},{View.Focus.z:0} map {Sky.MapCentre.x:0},{Sky.MapCentre.z:0} r {Sky.MapRadius:0}; banks:");
        foreach (var (fog, start, size) in Banks)
            if (fog != null) sb.Append($" {fog.transform.position.x:0},{fog.transform.position.y:0.0},{fog.transform.position.z:0} size {size:0} mfp {fog.parameters.meanFreePath:0.0} active {fog.isActiveAndEnabled};");
        return sb.ToString();
    }

    public static void NoMask()
    {
        foreach (var (fog, _, _) in Banks)
        {
            if (fog == null) continue;
            var p = fog.parameters;
            p.volumeMask = null;
            fog.parameters = p;
        }
    }

    // Test: the first bank to the middle of the view.
    public static void BankHere()
    {
        if (Banks.Count == 0) return;
        var b = Banks[0];
        Banks[0] = (b.Fog, View.Focus + new Vector3(0f, 1.5f, 0f) - Sky.Drift * (0.35f * (Time.time - Sky.RoundStart)), b.Size);
    }

    public static void Restore()
    {
        Amount = 0f;
        _gloom = 0f;
        Volumetrics(false);
        if (_volume != null) _volume.weight = 0f;
        foreach (var b in Banks) if (b.Fog != null) Object.Destroy(b.Fog.gameObject);
        Banks.Clear();
        _bankRound = -1;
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
