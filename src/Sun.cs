using DiceKingdoms.Environment;
using Il2CppInterop.Runtime;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.HighDefinition;
using Object = UnityEngine.Object;

namespace Weather;

// Daylight, fuller than the game's own (a sun of one colour all day, the sky's light nearly as strong as the sun's, no
// ambient occlusion, shadows spread thin over 500 units):
//  - the sun's colour follows its height: white at midday, golden in the late afternoon, orange low on the horizon;
//  - the sun a little stronger and the sky's light a little weaker by day, so shadows are deeper (and, lit by the
//    blue sky, a little blue against the warm sun);
//  - ambient occlusion: shade in corners, under trees, where buildings stand close;
//  - contact shadows: small things (villagers, fences, crops) shadow the ground right where they stand;
//  - the shadow cascades fitted to what the camera sees, so shadows are sharp;
//  - fair-weather clouds now and then on a clear day, whose shadows drift over the land and the sea: at the camera's
//    usual height from clouds of our own that only cast shadows (the game hides its clouds near the camera); from far
//    out, where the game's clouds show, from theirs (see Overcast);
//  - round a storm, out to nearly three times its size, broken cloud: a weaker, greyer sun, lighter shade (more of
//    the light from the whole sky), cloud shadows close together with patches of sun breaking through between them;
//  - a finer shadow map for the sun (the game's is coarse: shadow edges ragged, worst with a low sun).
internal static class Sun
{
    static GameObject _go;
    static Volume _volume;
    static AmbientOcclusion _ao;
    static ContactShadows _contact;
    static HDShadowSettings _shadows;
    static IndirectLightingController _indirect;
    static Light _light;
    static DayNightCycle _cycle;
    static Color _origColour;
    static float _origMax = -1f, _nextFind;
    static bool _contactOn;
    public static float Fair { get; private set; }
    public static float Elevation { get; private set; }
    public static float TestFair = -1f, Boost = 1.3f, SkyLight = 0.66f, Occlusion = 1f, Glow = 0.65f;
    static GameObject _duskGo;
    static Volume _dusk;
    static GradientSky _duskSky;
    public static float Dusk { get; private set; }
    public static bool FitShadows = true;
    public static float LowBoost = 0.9f;
    public static int ShadowRes = 2048;
    static int _origRes, _shadowRes;
    static bool _origResOverride;
    // How much of the broken cloud round a storm is here (past the storm's own darkness).
    public static float Fringe { get; private set; }
    public static float TestFringe = -1f;

    public static void Frame(float dt, float t)
    {
        if (!Plugin.Sunlight.Value) { if (_go != null || _origMax >= 0f) Restore(); return; }
        if (_go == null) Make();
        Find();
        float night = Day.NightLevel, storm = Sky.StormLevel;
        float day = 1f - night;
        float raw = 1f;
        if (_light != null)
        {
            var fwd = (Vector3)_light.transform.forward;
            raw = -fwd.y;
            Elevation = Mathf.Clamp01(raw);
            _light.color = Warm(Elevation);
        }
        // A sunset (and sunrise) sky: warmest with the sun on the horizon, gone by the time it is some 15 degrees up
        // or well set; less of it under cloud. The sky's light warms with it, and the fog that takes the sky's colour.
        float glow = raw >= 0.05f ? 1f - Mathf.SmoothStep(0f, 1f, (raw - 0.05f) / 0.22f) : Mathf.SmoothStep(0f, 1f, (raw + 0.12f) / 0.17f);
        Dusk = glow * Glow * (1f - 0.8f * Sky.CloudLevel) * (1f - night * 0.7f);
        _dusk.weight = Dusk;
        // A low sun is weak in the game (its curve, and the slant of its light on the ground): a golden hour wants it
        // bright on what faces it, so it is stronger the lower it is, until it reaches the horizon.
        float low = 1f + LowBoost * (1f - Mathf.SmoothStep(0f, 1f, (Elevation - 0.1f) / 0.35f)) * Mathf.SmoothStep(0f, 1f, Elevation / 0.06f);
        // Round a storm: the sun dimmer and greyer, through broken cloud.
        float fringe = TestFringe >= 0f ? TestFringe : Plugin.Clouds.Value ? Mathf.Clamp01(Thunder.FringeAt(View.Focus, t) - storm * 0.8f) : 0f;
        Fringe = TestFringe >= 0f ? fringe : Mathf.MoveTowards(Fringe, fringe, dt * 0.1f);
        if (_light != null) _light.color = Color.Lerp(Warm(Elevation), new Color(0.93f, 0.95f, 1f), Fringe * 0.5f);
        if (_cycle != null && _origMax >= 0f) _cycle.sunMaxIntensity = _origMax * Mathf.Lerp(1f, Boost * low * (1f - 0.3f * Fringe), day);
        // (Under broken cloud more of the light comes from the whole sky: shade there is lighter.)
        _indirect.indirectDiffuseLightingMultiplier.value = Mathf.Lerp(1f, SkyLight, day * (1f - 0.6f * storm) * (1f - 0.8f * Fringe)) * (1f + 0.25f * Fringe * day);
        _ao.intensity.value = Occlusion;
        if (FitShadows) Fit();
        else { _fitMax = -1f; _shadows.maxShadowDistance.value = 500f; _shadows.cascadeShadowSplit0.value = 0.05f; _shadows.cascadeShadowSplit1.value = 0.15f; _shadows.cascadeShadowSplit2.value = 0.3f; }
        if (!_contactOn) _contactOn = CameraBits.Want(FrameSettingsField.ContactShadows, true);
        // A few clouds on a clear day, coming and going over some minutes; none at night (no shadows to cast).
        float drift = Noise.Perlin(t * 0.004f + 17.3f, 3.7f);
        Fair = TestFair >= 0f ? TestFair : Mathf.Clamp01((drift - 0.35f) * 2.2f) * day * (Plugin.Clouds.Value ? 1f : 0f);
        Shade(dt, t);
        Smoke();
        _volume.weight = 1f;
    }

    // ---- no shadows from smoke ----

    // The game's particles (chimney smoke) cast the sun's shadows as if they were solid: from each puff a dark blot lies
    // off across the ground, far from the house with a low sun. Smoke that thin throws no shadow one sees.
    static readonly System.Collections.Generic.List<(ParticleSystemRenderer r, ShadowCastingMode was)> Unshadowed = new();
    static float _nextSmoke;
    public static bool SmokeShadows;

    static void Smoke()
    {
        if (SmokeShadows || Time.unscaledTime < _nextSmoke) return;
        _nextSmoke = Time.unscaledTime + 2f;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        Unshadowed.RemoveAll(x => x.r == null);
        foreach (var r in Object.FindObjectsOfType<ParticleSystemRenderer>())
            if (r != null && r.shadowCastingMode != ShadowCastingMode.Off) { Unshadowed.Add((r, r.shadowCastingMode)); r.shadowCastingMode = ShadowCastingMode.Off; }
        SmokeMs = (float)sw.Elapsed.TotalMilliseconds;
    }
    static float SmokeMs;

    static void Unsmoke()
    {
        foreach (var (r, was) in Unshadowed) if (r != null) r.shadowCastingMode = was;
        Unshadowed.Clear();
    }

    // ---- the shadows of fair-weather clouds ----

    // Clouds no one sees (the game's own cloud mesh, drawn only into the sun's shadows) some way above the land,
    // drifting with the wind: their shadows are real ones, falling on everything, as the game's own clouds' do.
    const float CellSize = 34f, Altitude = 28f;
    const int CellReach = 3;
    static readonly System.Collections.Generic.List<GameObject> Puffs = new();
    static Mesh _puffMesh;
    static Material _puffMat;
    static Vector3 _drift;
    public static float CloudCover = 0.42f;
    public static int PuffsShown { get; private set; }
    const int MaxPuffs = 320;

    static void Shade(float dt, float t)
    {
        var cam = View.Cam;
        float camY = cam != null ? ((Vector3)cam.transform.position).y : 40f;
        // None above the clouds (where the game's own show, with their shadows) or at night.
        float below = (1f - Mathf.SmoothStep(0f, 1f, (camY - 55f) / 35f)) * (1f - Day.NightLevel);
        float k = Fair * below;
        bool near = Plugin.Clouds.Value && (Fringe > 0.01f || TestFringe >= 0f);
        // With the clouds' wind (see Overcast), not the gusts at the ground.
        _drift += Overcast.Steering * dt;
        int used = 0;
        if ((k > 0.02f || near && below > 0.02f) && Puffing())
        {
            float cover = CloudCover * k;
            // Round the place on the clouds' level whose shadows fall round the view: towards the sun, far with a low one.
            var f = View.Focus;
            if (_light != null)
            {
                var up = -(Vector3)_light.transform.forward;
                float reach = Altitude / Mathf.Max(up.y, 0.25f);
                f.x += up.x * reach; f.z += up.z * reach;
            }
            int gx0 = Mathf.FloorToInt((f.x - _drift.x) / CellSize), gz0 = Mathf.FloorToInt((f.z - _drift.z) / CellSize);
            for (int gz = gz0 - CellReach; gz <= gz0 + CellReach; gz++)
                for (int gx = gx0 - CellReach; gx <= gx0 + CellReach; gx++)
                {
                    float cx = (gx + 0.2f + 0.6f * Hash(gx, gz, 11)) * CellSize + _drift.x, cz = (gz + 0.2f + 0.6f * Hash(gx, gz, 12)) * CellSize + _drift.z;
                    // Round a storm the cloud is broken but close: more of the cells hold a cloud, and bigger ones.
                    float broken = near ? (TestFringe >= 0f ? TestFringe : Mathf.Clamp01(Thunder.FringeAt(new Vector3(cx, 0f, cz), t))) * below : 0f;
                    // A cloud grows as the cover rises past its own level and shrinks away as it falls (no popping).
                    float grow = Mathf.Clamp01((Mathf.Max(cover, broken * 0.9f) - Hash(gx, gz, 7)) / 0.1f);
                    if (grow <= 0.02f) continue;
                    grow = grow * grow * (3f - 2f * grow);
                    float size = (6f + 8f * Hash(gx, gz, 13)) * (1f + 0.6f * broken) * grow;
                    int n = 4 + (int)(Hash(gx, gz, 14) * 4f) + (int)(broken * 3f);
                    for (int i = 0; i < n && used < MaxPuffs; i++)
                    {
                        float ox = (Hash(gx * 31 + i, gz, 15) - 0.5f) * size * 1.6f, oz = (Hash(gx, gz * 31 + i, 16) - 0.5f) * size * 1.1f;
                        float sc = size * (0.45f + 0.4f * Hash(gx + i, gz - i, 17));
                        var tr = Puff(used++).transform;
                        // (The turn belongs to the puff, not to the slot it is drawn with this frame.)
                        tr.position = new UnityEngine.Vector3(cx + ox, Altitude + Hash(gx - i, gz + i, 18) * 3f, cz + oz);
                        tr.rotation = Quaternion.Euler(0f, Hash(gx + 7 * i, gz - 3 * i, 19) * 360f, 0f);
                        tr.localScale = new UnityEngine.Vector3(sc, sc * 0.45f, sc);
                    }
                }
        }
        for (int i = used; i < Puffs.Count; i++) if (Puffs[i] != null && Puffs[i].activeSelf) Puffs[i].SetActive(false);
        PuffsShown = used;
    }

    static bool Puffing()
    {
        if (_puffMesh != null && _puffMat != null) return true;
        var clouds = Object.FindObjectOfType<Clouds>();
        var lit = Shader.Find("HDRP/Lit");
        if (clouds == null || clouds.cloudMesh == null || lit == null) return false;
        _puffMesh = clouds.cloudMesh;
        // (The game's cloud material draws only through its own instancing; a plain one casts the shadow.)
        _puffMat = new Material(lit) { name = "dice-weather-cloud-shadow" };
        _puffMat.hideFlags = HideFlags.HideAndDontSave;
        return true;
    }

    static GameObject Puff(int i)
    {
        while (Puffs.Count <= i) Puffs.Add(null);
        var go = Puffs[i];
        if (go == null)
        {
            go = new GameObject("dice-weather-cloud-shadow");
            Object.DontDestroyOnLoad(go);
            go.AddComponent<MeshFilter>().sharedMesh = _puffMesh;
            var r = go.AddComponent<MeshRenderer>();
            r.sharedMaterial = _puffMat;
            r.shadowCastingMode = ShadowCastingMode.ShadowsOnly;
            r.receiveShadows = false;
            Puffs[i] = go;
        }
        if (!go.activeSelf) go.SetActive(true);
        return go;
    }

    static float Hash(int x, int y, int salt)
    {
        uint h = (uint)(x * 374761393 + y * 668265263 + salt * 1442695041);
        h = (h ^ (h >> 13)) * 1274126177u;
        return ((h ^ (h >> 16)) & 0xFFFFFF) / 16777215f;
    }

    // Sunlight by the sun's height (the sine of it): the colour of a low sun through more air.
    static Color Warm(float e)
    {
        if (e < 0.08f) return Color.Lerp(new Color(1f, 0.42f, 0.18f), new Color(1f, 0.55f, 0.28f), e / 0.08f);
        if (e < 0.17f) return Color.Lerp(new Color(1f, 0.55f, 0.28f), new Color(1f, 0.72f, 0.47f), (e - 0.08f) / 0.09f);
        if (e < 0.3f) return Color.Lerp(new Color(1f, 0.72f, 0.47f), new Color(1f, 0.86f, 0.68f), (e - 0.17f) / 0.13f);
        if (e < 0.5f) return Color.Lerp(new Color(1f, 0.86f, 0.68f), new Color(1f, 0.94f, 0.84f), (e - 0.3f) / 0.2f);
        return Color.Lerp(new Color(1f, 0.94f, 0.84f), new Color(1f, 0.97f, 0.92f), Mathf.Clamp01((e - 0.5f) / 0.2f));
    }

    // The shadow cascades over the stretch of ground the camera sees (from about two thirds of its distance to the
    // point it looks at, to about twice that), not over 500 units.
    // The shadow cascades fitted to what the camera sees: the whole view, the ground at every edge and corner of the
    // screen (by its depth from the camera, which is what the cascades are cut by), with room for tall things and a
    // camera that moves on before the next fit. The range only changes when the view needs more than it has, or much
    // less (by a third): while the camera pans or stands, nothing changes, and the shadows keep still (cascades that
    // change every frame make shadow edges crawl). The cascades are cut closer together near the camera (a practical
    // split: part even, part by ratio), where every shadow is seen biggest.
    static float _fitMax = -1f, _fitNear = -1f;
    public static float SplitLambda = 0.9f;

    static void Fit()
    {
        var cam = View.Cam;
        if (cam == null) return;
        var tr = cam.transform;
        var eye = (Vector3)tr.position;
        var fwd = (Vector3)tr.forward;
        float near = 1e9f, far = 0f;
        for (int j = 0; j < 3; j++)
            for (int i = 0; i < 3; i++)
            {
                float d = Depth(cam, eye, fwd, i * 0.5f, j * 0.5f);
                near = Mathf.Min(near, d);
                far = Mathf.Max(far, d);
            }
        float need = Mathf.Min(500f, far * 1.12f + 6f);
        near = Mathf.Max(near, 2f);
        bool grow = need > _fitMax, shrink = need < _fitMax * 0.68f;
        bool moved = _fitNear < 0f || Mathf.Abs(near - _fitNear) > 0.25f * _fitNear;
        if (_fitMax > 0f && !grow && !shrink && !moved) return;
        if (grow || shrink || _fitMax < 0f) _fitMax = Mathf.Clamp(need * 1.08f, 30f, 500f);
        _fitNear = near;
        float f = _fitMax;
        // Where the cuts start: the nearest ground in view, less room for tall things near the bottom of the screen
        // (they stand nearer the camera than the ground there). From high up nothing is near, and the cuts gather where
        // the view is.
        float n = Mathf.Clamp(Mathf.Max(near * 0.5f, near - 12f), 2f, f * 0.8f);
        _shadows.maxShadowDistance.value = f;
        _shadows.cascadeShadowSplit0.value = Mathf.Clamp(Split(n, f, 1) / f, 0.02f, 0.9f);
        _shadows.cascadeShadowSplit1.value = Mathf.Clamp(Split(n, f, 2) / f, 0.04f, 0.95f);
        _shadows.cascadeShadowSplit2.value = Mathf.Clamp(Split(n, f, 3) / f, 0.08f, 0.98f);
    }

    // Test: "sun shadow KEY VALUE": contact 0/1, normal / slope bias on the sun, lambda, fit 0/1, res N.
    public static string Shadow(string key, float v)
    {
        var hd = _light != null ? _light.GetComponent<HDAdditionalLightData>() : null;
        switch (key)
        {
            case "contact": if (_contact != null) _contact.enable.value = v > 0.5f; break;
            case "length": if (_contact != null) _contact.length.value = v; break;
            case "opacity": if (_contact != null) _contact.opacity.value = v; break;
            case "samples": if (_contact != null) _contact.sampleCount = (int)v; break;
            case "normal": if (hd != null) hd.normalBias = v; break;
            case "slope": if (hd != null) hd.slopeBias = v; break;
            case "lambda": SplitLambda = v; _fitMax = -1f; break;
            case "fit": FitShadows = v > 0.5f; _fitMax = -1f; break;
            case "res": ShadowRes = (int)v; Restore(); break;
            case "smoke": SmokeShadows = v > 0.5f; if (SmokeShadows) Unsmoke(); break;
        }
        return hd != null ? $"sun shadow: normal bias {hd.normalBias:0.00}, slope bias {hd.slopeBias:0.00}, max depth bias {hd.maxDepthBias:0.00}, filter {hd.filterSampleCount}/{hd.blockerSampleCount}, angular {hd.angularDiameter:0.00}, near plane {hd.shadowNearPlane:0.00}" : "sun shadow: no sun yet";
    }

    static float Split(float n, float f, int i)
    {
        float k = i / 4f;
        return SplitLambda * n * Mathf.Pow(f / n, k) + (1f - SplitLambda) * (n + (f - n) * k);
    }

    // How deep (along the camera's view) the ground is through this point of the screen; 500 past the horizon.
    static float Depth(Camera cam, Vector3 eye, Vector3 fwd, float x, float y)
    {
        var ray = cam.ViewportPointToRay(new UnityEngine.Vector3(x, y, 0f));
        var o = (Vector3)ray.origin;
        var d = (Vector3)ray.direction;
        if (d.y > -0.02f) return 500f;
        float along = o.y / -d.y;
        var hit = o + d * along;
        return Mathf.Min(500f, Vector3.Dot(hit - eye, fwd));
    }

    static void Find()
    {
        if (_light != null && _cycle != null) return;
        if (Time.unscaledTime < _nextFind) return;
        _nextFind = Time.unscaledTime + 2f;
        _cycle = Object.FindObjectOfType<DayNightCycle>();
        if (_cycle == null) return;
        _light = _cycle.sun;
        if (_light == null) return;
        _origColour = _light.color;
        _origMax = _cycle.sunMaxIntensity;
        var hd = _light.GetComponent<HDAdditionalLightData>();
        if (hd != null && hd.shadowResolution != null)
        {
            _origResOverride = hd.shadowResolution.useOverride;
            _origRes = hd.shadowResolution.@override;
            if (ShadowRes > 0) { hd.shadowResolution.useOverride = true; hd.shadowResolution.@override = ShadowRes; }
            _shadowRes = hd.shadowResolution.useOverride ? hd.shadowResolution.@override : -hd.shadowResolution.level;
        }
    }

    static void Make()
    {
        _go = new GameObject("dice-weather-sun");
        Object.DontDestroyOnLoad(_go);
        _volume = _go.AddComponent<Volume>();
        var profile = ScriptableObject.CreateInstance(Il2CppType.Of<VolumeProfile>()).Cast<VolumeProfile>();
        profile.name = "dice-weather-sun";
        _ao = profile.Add(Il2CppType.Of<AmbientOcclusion>(), true).Cast<AmbientOcclusion>();
        _ao.intensity.value = Occlusion;
        _ao.radius.value = 1.3f;
        _ao.directLightingStrength.value = 0.2f;
        _contact = profile.Add(Il2CppType.Of<ContactShadows>(), true).Cast<ContactShadows>();
        // Short and soft, with enough steps along each ray: long contact shadows from a low sun march in visible steps
        // and leave lines and speckles at the edges of the real shadows.
        _contact.enable.value = true;
        _contact.length.value = 0.15f;
        _contact.distanceScaleFactor.value = 0.5f;
        _contact.maxDistance.value = 300f;
        _contact.fadeDistance.value = 30f;
        _contact.opacity.value = 0.7f;
        _contact.quality.overrideState = true;
        _contact.quality.value = 3;                 // our own numbers, not the quality level's
        _contact.m_SampleCount.overrideState = true;
        _contact.sampleCount = 24;
        _shadows = profile.Add(Il2CppType.Of<HDShadowSettings>(), false).Cast<HDShadowSettings>();
        _shadows.maxShadowDistance.overrideState = true;
        _shadows.cascadeShadowSplit0.overrideState = true;
        _shadows.cascadeShadowSplit1.overrideState = true;
        _shadows.cascadeShadowSplit2.overrideState = true;
        _indirect = profile.Add(Il2CppType.Of<IndirectLightingController>(), false).Cast<IndirectLightingController>();
        _indirect.indirectDiffuseLightingMultiplier.overrideState = true;
        _volume.isGlobal = true;
        _volume.priority = 61f;
        _volume.weight = 0f;
        _volume.sharedProfile = profile;
        // The sunset sky, laid over the game's sky as far as Dusk says (its own volume, as the weight is the amount).
        _duskGo = new GameObject("dice-weather-dusk");
        Object.DontDestroyOnLoad(_duskGo);
        _dusk = _duskGo.AddComponent<Volume>();
        var dusk = ScriptableObject.CreateInstance(Il2CppType.Of<VolumeProfile>()).Cast<VolumeProfile>();
        dusk.name = "dice-weather-dusk";
        _duskSky = dusk.Add(Il2CppType.Of<GradientSky>(), false).Cast<GradientSky>();
        _duskSky.top.overrideState = true; _duskSky.top.value = new Color(0.2f, 0.24f, 0.6f);
        _duskSky.middle.overrideState = true; _duskSky.middle.value = new Color(1f, 0.56f, 0.42f);
        _duskSky.bottom.overrideState = true; _duskSky.bottom.value = new Color(1f, 0.66f, 0.34f);
        _dusk.isGlobal = true;
        _dusk.priority = 62f;
        _dusk.weight = 0f;
        _dusk.sharedProfile = dusk;
    }

    // Test: what casts the sun's shadows round the view, by kind (into casters.txt).
    public static string Casters(float r)
    {
        var f = View.Focus;
        var groups = new System.Collections.Generic.Dictionary<string, (int n, float y, float size, string where)>();
        foreach (var rd in Object.FindObjectsOfType<Renderer>())
        {
            if (rd == null || !rd.enabled || !rd.gameObject.activeInHierarchy || rd.shadowCastingMode == ShadowCastingMode.Off) continue;
            var b = rd.bounds;
            var c = (Vector3)b.center;
            if ((c.x - f.x) * (c.x - f.x) + (c.z - f.z) * (c.z - f.z) > r * r) continue;
            var m = rd.sharedMaterial;
            string name = rd.name;
            int cut = name.IndexOf(" (");
            if (cut > 0) name = name.Substring(0, cut);
            string key = $"{rd.GetIl2CppType().Name} '{name}' shader '{m?.shader?.name}' material '{m?.name}' {rd.shadowCastingMode}";
            groups.TryGetValue(key, out var g);
            string where = g.where;
            if (where == null) { var t = rd.transform; where = t.name; for (var u = t.parent; u != null; u = u.parent) where = u.name + "/" + where; }
            groups[key] = (g.n + 1, g.y + c.y, g.size + ((Vector3)b.size).magnitude, where);
        }
        var sb = new System.Text.StringBuilder();
        foreach (var kv in System.Linq.Enumerable.OrderByDescending(groups, x => x.Value.n))
            sb.AppendLine($"{kv.Value.n,4}  y {kv.Value.y / kv.Value.n:0.00} size {kv.Value.size / kv.Value.n:0.00}  {kv.Key}  e.g. {kv.Value.where}");
        System.IO.File.WriteAllText(System.IO.Path.Combine(BepInEx.Paths.CachePath, "weather", "casters.txt"), sb.ToString());
        return $"casters: {groups.Count} kinds within {r} of {f}";
    }

    public static string Describe() =>
        $"sun: elevation {Elevation:0.00} colour {(_light != null ? _light.color.ToString() : "-")} max {(_cycle != null ? _cycle.sunMaxIntensity : -1f):0.00} (game {_origMax:0.00}), sky light {(_indirect != null ? _indirect.indirectDiffuseLightingMultiplier.value : -1f):0.00}, AO {Occlusion}, shadows to {(_shadows != null ? _shadows.maxShadowDistance.value : -1f):0} (splits {(_shadows != null ? $"{_shadows.cascadeShadowSplit0.value:0.000}/{_shadows.cascadeShadowSplit1.value:0.000}/{_shadows.cascadeShadowSplit2.value:0.000}" : "-")}, near {_fitNear:0}), contact {_contactOn}{(_contact != null && !_contact.enable.value ? " (off)" : "")}, fair clouds {Fair:0.00} ({PuffsShown} shadow puffs{(PuffsShown > 0 && Puffs[0] != null ? $", first at {Puffs[0].transform.position} size {Puffs[0].transform.localScale.x:0.0}" : "")}), storm fringe {Fringe:0.00}, shadow map {_shadowRes}, dusk {Dusk:0.00}, smoke without shadows {Unshadowed.Count} (scan {SmokeMs:0.00} ms)";

    public static void Restore()
    {
        if (_light != null)
        {
            _light.color = _origColour;
            var hd = _light.GetComponent<HDAdditionalLightData>();
            if (hd != null && hd.shadowResolution != null) { hd.shadowResolution.useOverride = _origResOverride; hd.shadowResolution.@override = _origRes; }
        }
        foreach (var go in Puffs) if (go != null) Object.Destroy(go);
        Unsmoke();
        Fringe = 0f;
        _fitMax = _fitNear = -1f;
        Puffs.Clear();
        if (_puffMat != null) Object.Destroy(_puffMat);
        _puffMesh = null; _puffMat = null;
        if (_cycle != null && _origMax >= 0f) _cycle.sunMaxIntensity = _origMax;
        _origMax = -1f;
        _light = null;
        _cycle = null;
        if (_contactOn) { CameraBits.Want(FrameSettingsField.ContactShadows, false); _contactOn = false; }
        if (_go != null) Object.Destroy(_go);
        if (_duskGo != null) Object.Destroy(_duskGo);
        _go = null; _duskGo = null;
        _volume = null; _dusk = null;
        Dusk = 0f;
        Fair = 0f;
    }
}
