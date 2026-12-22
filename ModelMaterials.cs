using System;
using System.Collections.Generic;
using System.Linq;
using MariesWardrobe.Gltf;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using UnityEngine;

namespace MariesWardrobe;

/// <summary>
/// A model skin's materials: HDRP/Lit, set up from the glTF materials the way Blender exports them (the Model
/// Replacer's material builder): base colour texture times its colour (baked in), metallic/roughness and occlusion
/// into HDRP's mask map, normal map, emission, alpha clip or blend (as a clip), double-sided. The colour texture also
/// goes in _MainTex, which the game's first person materials read their colour from.
/// </summary>
internal static class ModelMaterials
{
    private static Shader _lit;
    private static bool _litLooked;

    /// <summary>HDRP's emission is in physical units: glTF's 0..1 emissive colour is scaled up to show as a glow.</summary>
    private const float EmissionScale = 300f;

    private static Shader Lit
    {
        get
        {
            if (!_litLooked || (_lit is not null && !Util.Alive(_lit)))
            {
                _litLooked = true;
                try { _lit = Shader.Find("HDRP/Lit"); } catch { _lit = null; }
            }
            return _lit;
        }
    }

    public static readonly GMaterial Default = new() { Name = "default", Metallic = 0f, Roughness = 0.6f };

    /// <summary>
    /// A material for each glTF material (and one for parts without), or null where none could be made.
    ///
    /// The game build only has the HDRP/Lit shader variants its own materials use; a material asking for another
    /// combination of features gets a variant without some of them - without the mask map it came out as a black
    /// mirror (metallic and smoothness at their defaults, 1). So the material is a copy of one of the game's own HDRP/Lit
    /// materials with the closest set of features (mask map, normal map, alpha clip, two-sided), its features kept as
    /// they are and given the model's textures and values; and metallic and smoothness are set as plain values too, in
    /// case the mask map isn't read after all.
    /// </summary>
    public static Material Make(GMaterial g, GltfScene s, string skin, Material fallback, Dictionary<string, Texture2D> cache, List<Texture2D> made)
    {
        bool cut = g.AlphaMode is "MASK" or "BLEND";
        bool glow = g.EmissiveTex >= 0 && (g.Emissive[0] > 0f || g.Emissive[1] > 0f || g.Emissive[2] > 0f);
        Material m = null;
        bool fresh = false;
        try
        {
            var template = Template(cut, g.DoubleSided, glow);
            if (template is not null) m = new Material(template);
            else
            {
                var lit = Lit;
                if (lit is not null) m = new Material(lit);
                else if (Util.Alive(fallback)) m = new Material(fallback);
                fresh = true;
            }
        }
        catch (Exception e) { Plugin.L.LogWarning($"Model skin '{skin}': a material couldn't be made ({e.Message})."); }
        if (m is null) return null;
        m.name = $"CSC {skin} {g.Name}";
        m.hideFlags = HideFlags.HideAndDontSave;
        try { Setup(m, g, s, skin, cache, made, fresh); }
        catch (Exception e) { Util.Warn("model-material", e); }
        return m;
    }

    // ------------------------------------------------------------------ her own materials

    private static string NameKey(string name) =>
        System.Text.RegularExpressions.Regex.Replace(name ?? "", @"\s*\(Instance\)", "").Trim().ToLowerInvariant();

    /// <summary>Her materials (without a worn texture skin's copies) by name, " (Instance)" left out.</summary>
    public static Dictionary<string, Material> HerMaterials(IEnumerable<Renderer> renderers)
    {
        var res = new Dictionary<string, Material>();
        foreach (var r in renderers)
        {
            if (!Util.Alive(r)) continue;
            try
            {
                var mats = Skins.Original(r);
                if (mats is null) continue;
                for (int i = 0; i < mats.Length; i++)
                {
                    var m = mats[i];
                    if (!Util.Alive(m) || (m.hideFlags & HideFlags.DontSave) != 0) continue;
                    string key = NameKey(m.name);
                    if (key.Length > 0 && !res.ContainsKey(key)) res[key] = m;
                }
            }
            catch { }
        }
        return res;
    }

    /// <summary>Her material with this glTF material's name (Blender's ".001" forgiven), or null.</summary>
    public static Material HerMaterial(Dictionary<string, Material> hers, string name)
    {
        if (string.IsNullOrEmpty(name)) return null;
        if (hers.TryGetValue(NameKey(name), out var m) && Util.Alive(m)) return m;
        string bare = System.Text.RegularExpressions.Regex.Replace(name, @"\.\d{3}$", "");
        return bare != name && hers.TryGetValue(NameKey(bare), out m) && Util.Alive(m) ? m : null;
    }

    /// <summary>A copy of her material with the model's colour picture where hers has one.</summary>
    public static Material MakeFromHers(Material her, GMaterial g, GltfScene s, string skin, Dictionary<string, Texture2D> cache, List<Texture2D> made)
    {
        Material m;
        try { m = new Material(her); }
        catch (Exception e)
        {
            Plugin.L.LogWarning($"Model skin '{skin}': her material '{her.name}' couldn't be copied ({e.Message}).");
            return null;
        }
        m.name = $"CSC {skin} {g.Name}";
        m.hideFlags = HideFlags.HideAndDontSave;
        try
        {
            if (Tex(s, g.BaseColorTex) != null)
            {
                var baseTex = BaseColor(g, s, skin, cache, made);
                foreach (var prop in new[] { "_BaseColorMap", "_MainTex", "_BaseMap" })
                    if (m.HasProperty(prop) && Util.Alive(m.GetTexture(prop))) m.SetTexture(prop, baseTex);
            }
        }
        catch (Exception e) { Util.Warn("model-material", e); }
        return m;
    }

    // ------------------------------------------------------------------ the game's material to copy

    private static readonly Dictionary<string, Material> Templates = new();
    private static readonly HashSet<string> LoggedTemplates = new();

    // Features that change how a material looks or is mapped: a material with any of them isn't copied.
    private static readonly string[] Unwanted =
    {
        "_SURFACE_TYPE_TRANSPARENT", "_DETAIL_MAP", "_HEIGHTMAP", "_PIXEL_DISPLACEMENT", "_VERTEX_DISPLACEMENT",
        "_TESSELLATION_DISPLACEMENT", "_MAPPING_PLANAR", "_MAPPING_TRIPLANAR", "_EMISSIVE_MAPPING_PLANAR",
        "_EMISSIVE_MAPPING_TRIPLANAR", "_MATERIAL_FEATURE_SUBSURFACE_SCATTERING", "_MATERIAL_FEATURE_TRANSMISSION",
        "_MATERIAL_FEATURE_ANISOTROPY", "_MATERIAL_FEATURE_IRIDESCENCE", "_MATERIAL_FEATURE_SPECULAR_COLOR",
        "_MATERIAL_FEATURE_CLEAR_COAT", "_BENTNORMALMAP", "_TANGENTMAP", "_ANISOTROPYMAP", "_SUBSURFACE_MASK_MAP",
        "_THICKNESSMAP", "_IRIDESCENCE_THICKNESSMAP", "_SPECULARCOLORMAP", "_TRANSMITTANCECOLORMAP", "_REQUIRE_UV2",
        "_REQUIRE_UV3", "_NORMALMAP_TANGENT_SPACE1", "_LAYER_MASK_VERTEX_COLOR_MUL", "_LAYER_MASK_VERTEX_COLOR_ADD"
    };

    /// <summary>The loaded HDRP/Lit material with the features closest to these (cached per combination).</summary>
    private static Material Template(bool cut, bool twoSided, bool glow)
    {
        string key = $"{cut}:{twoSided}:{glow}";
        if (Templates.TryGetValue(key, out var known) && Util.Alive(known)) return known;
        Material best = null;
        int bestScore = 0;
        var lit = Lit;
        foreach (var obj in Resources.FindObjectsOfTypeAll(Il2CppInterop.Runtime.Il2CppType.Of<Material>()))
        {
            var m = obj?.TryCast<Material>();
            // The game's own only: not this mod's copies (model, skin and preview materials are all HideAndDontSave).
            if (!Util.Alive(m) || (m.hideFlags & HideFlags.DontSave) != 0) continue;
            try
            {
                var sh = m.shader;
                if (!Util.Alive(sh) || (lit is not null ? sh.Pointer != lit.Pointer : sh.name != "HDRP/Lit") || m.renderQueue >= 2500) continue;
                if (Unwanted.Any(m.IsKeywordEnabled)) continue;
                int score = 0;
                if (m.IsKeywordEnabled("_MASKMAP")) score += 20;
                if (m.IsKeywordEnabled("_NORMALMAP")) score += 20;
                if (m.IsKeywordEnabled("_NORMALMAP_TANGENT_SPACE")) score += 10;
                score += m.IsKeywordEnabled("_ALPHATEST_ON") == cut ? 6 : -2;
                score += m.IsKeywordEnabled("_DOUBLESIDED_ON") == twoSided ? 3 : -1;
                score += m.IsKeywordEnabled("_EMISSIVE_COLOR_MAP") == glow ? 3 : -1;
                if (m.HasProperty("_MaterialID") && Math.Abs(m.GetFloat("_MaterialID") - 1f) > 0.01f) continue; // standard only
                if (score > bestScore)
                {
                    bestScore = score;
                    best = m;
                }
            }
            catch { }
        }
        Templates[key] = best;
        if (LoggedTemplates.Add(key))
            Plugin.L.LogInfo(best is not null
                ? $"Model skins: materials{(cut ? " with alpha clip" : "")}{(twoSided ? ", two-sided" : "")}{(glow ? ", glowing" : "")} copy the game's '{best.name}' " +
                  $"(mask map {(best.IsKeywordEnabled("_MASKMAP") ? "yes" : "no")}, normal map {(best.IsKeywordEnabled("_NORMALMAP") ? "yes" : "no")})."
                : "Model skins: no HDRP/Lit material of the game's to copy; a new one is made (it may look too shiny).");
        return best;
    }

    private static void Setup(Material m, GMaterial g, GltfScene s, string skin, Dictionary<string, Texture2D> cache, List<Texture2D> made, bool fresh)
    {
        var baseTex = BaseColor(g, s, skin, cache, made);
        var mask = Mask(g, s, skin, cache, made);
        var normal = Normal(g, s, skin, cache, made);
        var emissive = g.EmissiveTex >= 0 ? Plain(g.EmissiveTex, false, "emissive", s, skin, cache, made) : null;

        void Tex(string name, Texture t)
        {
            if (!m.HasProperty(name)) return;
            m.SetTexture(name, t);
            m.SetTextureScale(name, Vector2.one);
            m.SetTextureOffset(name, Vector2.zero);
        }
        void Num(string name, float v)
        {
            if (m.HasProperty(name)) m.SetFloat(name, v);
        }
        void Col(string name, Color c)
        {
            if (m.HasProperty(name)) m.SetColor(name, c);
        }
        bool Has(string kw) => m.IsKeywordEnabled(kw);

        Tex("_BaseColorMap", baseTex);
        Tex("_MainTex", baseTex);
        Col("_BaseColor", Color.white);
        Col("_Color", Color.white);

        // Metallic and smoothness: from the mask map where the variant reads it, else these values.
        Tex("_MaskMap", mask);
        if (fresh) m.EnableKeyword("_MASKMAP");
        Num("_Metallic", Math.Clamp(g.Metallic, 0f, 1f));
        Num("_Smoothness", Math.Clamp(1f - g.Roughness, 0f, 1f));
        Num("_MetallicRemapMin", 0f);
        Num("_MetallicRemapMax", 1f);
        Num("_SmoothnessRemapMin", 0f);
        Num("_SmoothnessRemapMax", 1f);
        Num("_AORemapMin", 0f);
        Num("_AORemapMax", 1f);

        // Normal map: the model's, or a flat one where the copied material reads one.
        if (fresh)
        {
            m.EnableKeyword("_NORMALMAP_TANGENT_SPACE");
            if (normal is not null) m.EnableKeyword("_NORMALMAP");
            else m.DisableKeyword("_NORMALMAP");
        }
        if (Has("_NORMALMAP")) normal ??= Flat(cache, made);
        Tex("_NormalMap", normal);
        Tex("_BumpMap", normal);
        Num("_NormalScale", normal is not null ? g.NormalScale : 1f);

        float strength = Math.Max(0f, g.EmissiveStrength) * EmissionScale;
        var em = new Color(g.Emissive[0] * strength, g.Emissive[1] * strength, g.Emissive[2] * strength, 1f);
        bool glows = em.r > 0f || em.g > 0f || em.b > 0f;
        Col("_EmissiveColor", glows ? em : Color.black);
        Num("_EmissiveIntensity", 1f);
        Tex("_EmissiveColorMap", glows ? emissive : null);
        if (fresh)
        {
            if (glows && emissive is not null) m.EnableKeyword("_EMISSIVE_COLOR_MAP");
            else m.DisableKeyword("_EMISSIVE_COLOR_MAP");
        }

        // Alpha clip: on where the model wants it; off by a cutoff of 0 where the copied material has it.
        bool cutout = g.AlphaMode is "MASK" or "BLEND";
        Num("_AlphaCutoffEnable", cutout ? 1f : 0f);
        Num("_AlphaCutoff", cutout ? (g.AlphaMode == "MASK" ? g.AlphaCutoff : 0.5f) : 0f);
        if (cutout) m.EnableKeyword("_ALPHATEST_ON");
        else if (fresh) m.DisableKeyword("_ALPHATEST_ON");

        // Two-sided: the culling as the model wants (the keyword only flips the back faces' normals).
        Num("_DoubleSidedEnable", g.DoubleSided ? 1f : 0f);
        Num("_CullMode", g.DoubleSided ? 0f : 2f);
        Num("_CullModeForward", g.DoubleSided ? 0f : 2f);
        if (fresh)
        {
            Num("_DoubleSidedNormalMode", 1f);
            if (m.HasProperty("_DoubleSidedConstants")) m.SetVector("_DoubleSidedConstants", new Vector4(1f, 1f, -1f, 0f));
            if (g.DoubleSided) m.EnableKeyword("_DOUBLESIDED_ON");
            else m.DisableKeyword("_DOUBLESIDED_ON");
        }
    }

    /// <summary>A flat normal map (for a copied material that reads one, where the model has none).</summary>
    private static Texture2D Flat(Dictionary<string, Texture2D> cache, List<Texture2D> made)
    {
        if (cache.TryGetValue("flat", out var t) && Util.Alive(t)) return t;
        t = Solid(new Color32(128, 128, 255, 255), true, "CSC flat normal", made);
        cache["flat"] = t;
        return t;
    }

    // ------------------------------------------------------------------ textures

    private static GTexture Tex(GltfScene s, int index) =>
        index >= 0 && index < s.Textures.Count && s.Textures[index].Image >= 0 && s.Textures[index].Image < s.Images.Count
        && s.Images[s.Textures[index].Image].Data != null ? s.Textures[index] : null;

    private static Texture2D Decode(GltfScene s, GTexture t, bool linear, string what, string skin)
    {
        var img = s.Images[t.Image];
        var tex = new Texture2D(2, 2, TextureFormat.RGBA32, true, linear) { hideFlags = HideFlags.HideAndDontSave };
        bool ok;
        try { ok = ImageConversion.LoadImage(tex, img.Data, false); }
        catch { ok = false; }
        if (ok) return tex;
        UnityEngine.Object.Destroy(tex);
        Plugin.L.LogWarning($"Model skin '{skin}': the {what} image '{img.Name}' couldn't be loaded (PNG and JPG only).");
        return null;
    }

    private static void Sampling(Texture2D t, GTexture g)
    {
        t.wrapModeU = Wrap(g?.WrapS ?? 10497);
        t.wrapModeV = Wrap(g?.WrapT ?? 10497);
        bool nearest = g != null && g.MagFilter == 9728;
        t.filterMode = nearest ? FilterMode.Point : FilterMode.Trilinear;
        t.anisoLevel = nearest ? 0 : 4;
    }

    private static TextureWrapMode Wrap(int w) => w switch { 33071 => TextureWrapMode.Clamp, 33648 => TextureWrapMode.Mirror, _ => TextureWrapMode.Repeat };

    private static Texture2D Solid(Color32 c, bool linear, string name, List<Texture2D> made)
    {
        var t = new Texture2D(4, 4, TextureFormat.RGBA32, true, linear) { name = name, hideFlags = HideFlags.HideAndDontSave };
        var px = new Il2CppStructArray<Color32>(16);
        for (int i = 0; i < 16; i++) px[i] = c;
        t.SetPixels32(px);
        t.Apply(true, true);
        made.Add(t);
        return t;
    }

    private static readonly float[] ToLinear = Enumerable.Range(0, 256).Select(i =>
    {
        double c = i / 255.0;
        return (float)(c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4));
    }).ToArray();

    private static byte ToSrgb(float lin)
    {
        double c = Math.Clamp(lin, 0f, 1f);
        double s = c <= 0.0031308 ? c * 12.92 : 1.055 * Math.Pow(c, 1.0 / 2.4) - 0.055;
        return (byte)Math.Clamp((int)Math.Round(s * 255.0), 0, 255);
    }

    private static byte Byte(float v) => (byte)Math.Clamp((int)Math.Round(v * 255f), 0, 255);

    /// <summary>The base colour: the texture times the colour factor (baked in), or a plain colour.</summary>
    private static Texture2D BaseColor(GMaterial g, GltfScene s, string skin, Dictionary<string, Texture2D> cache, List<Texture2D> made)
    {
        var f = g.BaseColor;
        var t = Tex(s, g.BaseColorTex);
        string key = $"base:{(t != null ? t.Image : -1)}:{f[0]}:{f[1]}:{f[2]}:{f[3]}";
        if (cache.TryGetValue(key, out var hit)) return hit;
        Texture2D result = null;
        if (t != null)
        {
            var src = Decode(s, t, false, "base colour", skin);
            if (src is not null)
            {
                if (!(f[0] == 1f && f[1] == 1f && f[2] == 1f && f[3] == 1f))
                {
                    var px = src.GetPixels32();
                    int n = px.Length;
                    var lut = new byte[3][];
                    for (int k = 0; k < 3; k++)
                    {
                        lut[k] = new byte[256];
                        for (int i = 0; i < 256; i++) lut[k][i] = ToSrgb(ToLinear[i] * f[k]);
                    }
                    for (int i = 0; i < n; i++)
                    {
                        var c = px[i];
                        px[i] = new Color32(lut[0][c.r], lut[1][c.g], lut[2][c.b], Byte(c.a / 255f * f[3]));
                    }
                    src.SetPixels32(px);
                }
                result = src;
                result.name = $"CSC {skin} {g.Name} base";
                Sampling(result, t);
                result.Apply(true, true);
                made.Add(result);
            }
        }
        result ??= Solid(new Color32(ToSrgb(f[0]), ToSrgb(f[1]), ToSrgb(f[2]), Byte(f[3])), false, $"CSC {skin} {g.Name} base", made);
        cache[key] = result;
        return result;
    }

    /// <summary>HDRP's mask map: R metallic, G occlusion, B unused, A smoothness (from glTF's roughness).</summary>
    private static Texture2D Mask(GMaterial g, GltfScene s, string skin, Dictionary<string, Texture2D> cache, List<Texture2D> made)
    {
        var mrT = Tex(s, g.MetalRoughTex);
        var aoT = Tex(s, g.OcclusionTex);
        string key = $"mask:{(mrT != null ? mrT.Image : -1)}:{(aoT != null ? aoT.Image : -1)}:{g.Metallic}:{g.Roughness}:{g.OcclusionStrength}";
        if (cache.TryGetValue(key, out var hit)) return hit;
        Texture2D result;
        if (mrT == null && aoT == null)
            result = Solid(new Color32(Byte(g.Metallic), 255, 0, Byte(1f - g.Roughness)), true, $"CSC {skin} {g.Name} mask", made);
        else
        {
            var mr = mrT != null ? Decode(s, mrT, true, "metallic/roughness", skin) : null;
            var ao = aoT == null ? null : aoT.Image == mrT?.Image && mr is not null ? mr : Decode(s, aoT, true, "occlusion", skin);
            var size = mr ?? ao;
            if (size is null)
                result = Solid(new Color32(Byte(g.Metallic), 255, 0, Byte(1f - g.Roughness)), true, $"CSC {skin} {g.Name} mask", made);
            else
            {
                int w = size.width, h = size.height;
                var pmr = mr?.GetPixels32();
                var pao = ao is not null ? (ao == mr ? pmr : ao.GetPixels32()) : null;
                int aw = ao?.width ?? 1, ah = ao?.height ?? 1;
                var outPx = new Il2CppStructArray<Color32>(w * h);
                float str = Math.Clamp(g.OcclusionStrength, 0f, 1f);
                for (int y = 0; y < h; y++)
                {
                    int ay = ao is null ? 0 : Math.Min(ah - 1, (int)((y + 0.5f) * ah / h));
                    for (int x = 0; x < w; x++)
                    {
                        int i = y * w + x;
                        float metal = g.Metallic, rough = g.Roughness, occ = 1f;
                        if (pmr != null)
                        {
                            var c = pmr[i];
                            metal *= c.b / 255f;
                            rough *= c.g / 255f;
                        }
                        if (pao != null)
                        {
                            int ax = Math.Min(aw - 1, (int)((x + 0.5f) * aw / w));
                            occ = 1f + str * (pao[ay * aw + ax].r / 255f - 1f);
                        }
                        outPx[i] = new Color32(Byte(metal), Byte(occ), 0, Byte(1f - rough));
                    }
                }
                result = new Texture2D(w, h, TextureFormat.RGBA32, true, true) { name = $"CSC {skin} {g.Name} mask", hideFlags = HideFlags.HideAndDontSave };
                result.SetPixels32(outPx);
                Sampling(result, mrT ?? aoT);
                result.Apply(true, true);
                made.Add(result);
            }
            if (mr is not null) UnityEngine.Object.Destroy(mr);
            if (ao is not null && ao != mr) UnityEngine.Object.Destroy(ao);
        }
        cache[key] = result;
        return result;
    }

    /// <summary>A normal map, stored linear with alpha 1 (HDRP reads X from R or A and Y from G).</summary>
    private static Texture2D Normal(GMaterial g, GltfScene s, string skin, Dictionary<string, Texture2D> cache, List<Texture2D> made)
    {
        var t = Tex(s, g.NormalTex);
        if (t == null) return null;
        string key = $"normal:{t.Image}";
        if (cache.TryGetValue(key, out var hit)) return hit;
        var src = Decode(s, t, true, "normal", skin);
        if (src is null) return null;
        var px = src.GetPixels32();
        int n = px.Length;
        for (int i = 0; i < n; i++)
        {
            var c = px[i];
            if (c.a != 255) px[i] = new Color32(c.r, c.g, c.b, 255);
        }
        var result = new Texture2D(src.width, src.height, TextureFormat.RGBA32, true, true) { name = $"CSC {skin} {g.Name} normal", hideFlags = HideFlags.HideAndDontSave };
        result.SetPixels32(px);
        Sampling(result, t);
        result.Apply(true, true);
        UnityEngine.Object.Destroy(src);
        made.Add(result);
        cache[key] = result;
        return result;
    }

    private static Texture2D Plain(int index, bool linear, string what, GltfScene s, string skin, Dictionary<string, Texture2D> cache, List<Texture2D> made)
    {
        var t = Tex(s, index);
        if (t == null) return null;
        string key = $"{what}:{t.Image}:{linear}";
        if (cache.TryGetValue(key, out var hit)) return hit;
        var tex = Decode(s, t, linear, what, skin);
        if (tex is null) return null;
        tex.name = $"CSC {skin} {what}";
        Sampling(tex, t);
        tex.Apply(true, true);
        made.Add(tex);
        cache[key] = tex;
        return tex;
    }
}
