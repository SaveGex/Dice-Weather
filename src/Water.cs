using UnityEngine;

namespace Weather;

// Clear water: a glassy see-through material for rain drops and splashes, lit like the world so the drops catch the
// light of the sky, the sun and the lightning.
internal static class Water
{
    static Material _glass;

    // A material made see-through the way HDRP's own editor would set it up.
    public static void Transparent(Material m)
    {
        m.SetFloat("_SurfaceType", 1f);
        m.SetFloat("_BlendMode", 0f);
        m.SetFloat("_AlphaCutoffEnable", 0f);
        m.SetFloat("_SrcBlend", 1f);
        m.SetFloat("_DstBlend", 10f);
        m.SetFloat("_AlphaSrcBlend", 1f);
        m.SetFloat("_AlphaDstBlend", 10f);
        m.SetFloat("_ZWrite", 0f);
        m.SetFloat("_TransparentZWrite", 0f);
        m.SetFloat("_ZTestDepthEqualForOpaque", 4f);
        m.SetFloat("_ZTestTransparent", 4f);
        m.SetFloat("_CullMode", 0f);
        m.SetFloat("_CullModeForward", 0f);
        m.SetFloat("_DoubleSidedEnable", 1f);
        m.SetFloat("_EnableFogOnTransparent", 1f);
        m.SetFloat("_RenderQueueType", 4f);
        m.EnableKeyword("_SURFACE_TYPE_TRANSPARENT");
        m.EnableKeyword("_BLENDMODE_ALPHA");
        m.EnableKeyword("_BLENDMODE_PRESERVE_SPECULAR_LIGHTING");
        m.EnableKeyword("_ENABLE_FOG_ON_TRANSPARENT");
        m.EnableKeyword("_DOUBLESIDED_ON");
        m.DisableKeyword("_ALPHATEST_ON");
        m.SetShaderPassEnabled("TransparentDepthPrepass", false);
        m.SetShaderPassEnabled("TransparentDepthPostpass", false);
        m.SetShaderPassEnabled("TransparentBackface", false);
        m.SetShaderPassEnabled("MOTIONVECTORS", false);
        m.SetShaderPassEnabled("DistortionVectors", false);
        m.renderQueue = 3000;
    }

    // A see-through misty material in a colour (a twister's rope of cloud).
    public static Material Mist(Color colour, float smooth)
    {
        var lit = Shader.Find("HDRP/Lit");
        if (lit == null) return null;
        var m = new Material(lit) { name = "dice-weather-mist" };
        m.hideFlags = HideFlags.HideAndDontSave;
        Transparent(m);
        m.SetColor("_BaseColor", colour);
        m.SetFloat("_Smoothness", smooth);
        m.SetFloat("_Metallic", 0f);
        return m;
    }

    public static Material Glass()
    {
        if (_glass != null) return _glass;
        var lit = Shader.Find("HDRP/Lit");
        if (lit == null) return null;
        _glass = new Material(lit) { name = "dice-weather-water" };
        _glass.hideFlags = HideFlags.HideAndDontSave;
        Transparent(_glass);
        _glass.SetColor("_BaseColor", new Color(0.8f, 0.88f, 1f, 0.3f));
        _glass.SetFloat("_Smoothness", 0.95f);
        _glass.SetFloat("_Metallic", 0f);
        return _glass;
    }
}
