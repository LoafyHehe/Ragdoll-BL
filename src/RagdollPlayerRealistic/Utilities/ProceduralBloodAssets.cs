using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using MelonLoader;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace RagdollPlayerRealistic;

/// <summary>
/// Optimized photorealistic blood texture &amp; material manager for Meta Quest standalone:
/// - Packs all 4 blood decal styles into a SINGLE 1024x1024 (2x2 x 512px) mipmapped RGBA32 Atlas
///   uploaded non-readable to GPU RAM (zero UV bleed via 6px padding + 1 material/1 draw call!).
/// - Uses embedded photorealistic PNG assets normalized &amp; meniscus-enhanced on load, or
///   builds crisp harmonic radial bursts, wet meniscus pools, directional spray fans, and
///   teardrop wall drips procedurally if any PNG is missing.
/// - Discovers live SLZ lit/wet shaders (e.g. SLZ/Decal Lit Parallax, SLZ/Lit MAS Transparent)
///   and binds a wet mirror-smooth MAS map so blood reflects light realistically; falls back cleanly
///   to URP Particles Unlit / Sprites/Default with BloodLightSampler probe shading.
/// </summary>
public static class ProceduralBloodAssets
{
    public const int CellSize = 512;
    public const int AtlasSize = CellSize * 2; // 1024x1024 2x2 atlas
    public const int CellCount = 4;
    public const int AgeStageCount = 3; // Legacy fallback stage count

    public static int CurrentAtlasSize => AtlasSize;

    // Tintable high-contrast liquid blood palette (driven smoothly per-vertex in batched mesh)
    public static readonly Color ArterialColor = new Color(0.86f, 0.044f, 0.036f, 0.97f);
    public static readonly Color VenousColor = new Color(0.42f, 0.018f, 0.018f, 0.98f);
    public static readonly Color DriedColor = new Color(0.16f, 0.013f, 0.012f, 0.92f);

    public static Texture2D AtlasTexture { get; private set; }
    public static Texture2D DropletTexture { get; private set; }
    public static Texture2D WetMasTexture { get; private set; }

    public static Material DecalMaterial { get; private set; }
    public static Material ParticleMaterial { get; private set; }
    public static bool DecalIsLit { get; private set; }
    public static bool ParticleIsLit { get; private set; }

    // Legacy array kept ONLY if batched dynamic mesh fails on an unsupported GPU and Quad fallback engages
    public static Texture2D[] CellTextures { get; private set; }
    public static Material[,] DecalMaterials { get; private set; }

    private static bool _initialized;

    private static readonly string[] DecalShaderOrder =
    {
        "SLZ/Decal Lit Parallax",
        "SLZ/Lit MAS Transparent",
        "Universal Render Pipeline/Particles/Unlit (Particles)",
        "Universal Render Pipeline/Particles/Unlit",
        "Particles/Standard Unlit",
        "Sprites/Default",
        "Legacy Shaders/Particles/Alpha Blended",
        "Unlit/Transparent"
    };

    private static readonly string[] ParticleShaderOrder =
    {
        "Universal Render Pipeline/Particles/Unlit (Particles)",
        "Universal Render Pipeline/Particles/Unlit",
        "Sprites/Default",
        "Particles/Standard Unlit",
        "SLZ/Lit MAS Transparent",
        "Legacy Shaders/Particles/Alpha Blended",
        "Unlit/Transparent"
    };

    private static readonly string[] BannedShaderTokens =
    {
        "additive", "add ", "hdradd", "mod2x", "distort", "skybox",
        "glow", "emiss", "hologram", "laser", "forcefield", "highlight",
        "star", "falloff", "error", "hidden/"
    };

    private static readonly string[] DisabledKeywords =
    {
        "_SOFTPARTICLES_ON",
        "_FADING_ON",
        "_CAMERAFADING_ON",
        "_DISTORTION_ON",
        "_FLIPBOOKBLENDING_ON",
        "_FLIPBOOK_BLENDING",
        "_EMISSION",
        "_NORMALMAP",
        "_PARALLAXMAP",
        "_ALPHAMODULATE_ON",
        "_ALPHAPREMULTIPLY_ON",
        "_ADDITIVE_ON",
        "_ALPHATEST_ON"
    };

    public static Color SampleWetColor(float oxygenation)
    {
        return Color.Lerp(VenousColor, ArterialColor, Clamp01(oxygenation));
    }

    public static Color EvaluateAgedColor(Color initialWet, float age01)
    {
        float t = Clamp01(age01);
        float shaped = t * t * (3f - 2f * t);
        return Color.Lerp(initialWet, DriedColor, shaped);
    }

    public static Rect GetCellUvRect(int cellIndex)
    {
        int c = cellIndex & 3;
        int gx = c & 1;
        int gy = (c >> 1) & 1;
        // Inset by 6px inside each 512px quadrant for zero bilinear mip bleeding across cells
        const float pad = 6f / AtlasSize;
        const float span = 0.5f - pad * 2f;
        return new Rect(gx * 0.5f + pad, gy * 0.5f + pad, span, span);
    }

    public static int PickInitialAgeStage(Color wetColor)
    {
        return wetColor.r >= 0.60f ? 0 : 1;
    }

    public static int EvaluateAgeStage(int initialStage, float age01)
    {
        if (age01 >= 0.72f)
            return 2;
        if (age01 >= 0.34f && initialStage == 0)
            return 1;
        return initialStage < 0 ? 0 : (initialStage > 2 ? 2 : initialStage);
    }

    public static Material GetDecalMaterial(int cellIndex, int ageStage)
    {
        if (DecalMaterials != null)
        {
            int c = cellIndex & 3;
            int s = ageStage < 0 ? 0 : (ageStage >= AgeStageCount ? AgeStageCount - 1 : ageStage);
            if (DecalMaterials[c, s] != null)
                return DecalMaterials[c, s];
        }
        return DecalMaterial;
    }

    public static void EnsureInitialized()
    {
        EnsureInitialized(AtlasSize);
    }

    public static void EnsureInitialized(int _)
    {
        if (_initialized &&
            AtlasTexture != null &&
            DropletTexture != null &&
            IsMaterialHealthy(DecalMaterial) &&
            IsMaterialHealthy(ParticleMaterial))
        {
            return;
        }

        Dispose();

        try
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();

            WetMasTexture = BuildWetMasTexture();
            AtlasTexture = BuildCombinedAtlas(out int embeddedCount);
            DropletTexture = TryLoadEmbeddedDropletTexture() ?? BuildLiquidDropletTexture(64);

            Dictionary<string, Material> sceneMats = IndexSceneMaterialsByShader();

            DecalMaterial = BuildBestMaterial(
                "RPR_BloodAtlas_Mat",
                DecalShaderOrder,
                sceneMats,
                AtlasTexture,
                renderQueue: 2998,
                tint: Color.white,
                out bool decalLit);
            DecalIsLit = decalLit;

            ParticleMaterial = BuildBestMaterial(
                "RPR_BloodParticle_Mat",
                ParticleShaderOrder,
                sceneMats,
                DropletTexture,
                renderQueue: 3004,
                tint: Color.white,
                out bool particleLit);
            ParticleIsLit = particleLit;

            _initialized = DecalMaterial != null && ParticleMaterial != null;
            sw.Stop();

            MelonLogger.Msg(
                $"[RPR] Optimized blood assets ready ({embeddedCount}/4 embedded cells -> {AtlasSize}px mip atlas, " +
                $"decalShader='{DecalMaterial?.shader?.name ?? "null"}' lit={DecalIsLit}, " +
                $"particleShader='{ParticleMaterial?.shader?.name ?? "null"}') in {sw.ElapsedMilliseconds}ms.");
        }
        catch (Exception ex)
        {
            MelonLogger.Error($"[RPR] Blood asset init failed: {ex}");
            _initialized = false;
        }
    }

    /// <summary>
    /// Lazy-allocates per-cell/stage materials ONLY if dynamic mesh batching is unavailable on a device.
    /// </summary>
    public static void EnsureLegacyQuadFallbackReady()
    {
        if (DecalMaterials != null && CellTextures != null)
            return;

        CellTextures = new Texture2D[CellCount];
        string[] files = { "blood_burst.png", "blood_pool.png", "blood_spray.png", "blood_drip.png" };
        for (int c = 0; c < CellCount; c++)
        {
            CellTextures[c] = TryLoadEmbeddedRawTexture(files[c], $"RPR_FallbackCellTex_{c}")
                ?? BuildProceduralCellTexture(c, 256);
        }

        Color[] stageColors = { ArterialColor, VenousColor, DriedColor };
        DecalMaterials = new Material[CellCount, AgeStageCount];
        Shader baseShader = DecalMaterial != null ? DecalMaterial.shader : FindFallbackAlphaShader();

        for (int c = 0; c < CellCount; c++)
        {
            for (int s = 0; s < AgeStageCount; s++)
            {
                var mat = new Material(baseShader)
                {
                    name = $"RPR_QuadFallback_c{c}_s{s}",
                    mainTexture = CellTextures[c],
                    color = stageColors[s],
                    hideFlags = HideFlags.DontUnloadUnusedAsset
                };
                ConfigureMaterial(mat, CellTextures[c], 2995 + s, stageColors[s]);
                DecalMaterials[c, s] = mat;
            }
        }
    }

    public static bool IsHealthy()
    {
        return _initialized
            && AtlasTexture != null
            && DropletTexture != null
            && IsMaterialHealthy(DecalMaterial)
            && IsMaterialHealthy(ParticleMaterial);
    }

    public static void Dispose()
    {
        if (DecalMaterials != null)
        {
            for (int c = 0; c < CellCount; c++)
            {
                for (int s = 0; s < AgeStageCount; s++)
                {
                    if (DecalMaterials[c, s] != null)
                    {
                        Object.Destroy(DecalMaterials[c, s]);
                        DecalMaterials[c, s] = null;
                    }
                }
            }
            DecalMaterials = null;
        }

        if (CellTextures != null)
        {
            for (int i = 0; i < CellTextures.Length; i++)
            {
                if (CellTextures[i] != null)
                {
                    Object.Destroy(CellTextures[i]);
                    CellTextures[i] = null;
                }
            }
            CellTextures = null;
        }

        if (DecalMaterial != null) { Object.Destroy(DecalMaterial); DecalMaterial = null; }
        if (ParticleMaterial != null) { Object.Destroy(ParticleMaterial); ParticleMaterial = null; }
        if (AtlasTexture != null) { Object.Destroy(AtlasTexture); AtlasTexture = null; }
        if (DropletTexture != null) { Object.Destroy(DropletTexture); DropletTexture = null; }
        if (WetMasTexture != null) { Object.Destroy(WetMasTexture); WetMasTexture = null; }

        DecalIsLit = false;
        ParticleIsLit = false;
        _initialized = false;
    }

    private static Texture2D BuildCombinedAtlas(out int embeddedCount)
    {
        embeddedCount = 0;
        var atlasPixels = new Color32[AtlasSize * AtlasSize];
        string[] fileNames = { "blood_burst.png", "blood_pool.png", "blood_spray.png", "blood_drip.png" };

        for (int c = 0; c < CellCount; c++)
        {
            int ox = (c & 1) * CellSize;
            int oy = ((c >> 1) & 1) * CellSize;

            Color32[] cellBuf = TryDecodeEmbeddedToBuffer(fileNames[c], CellSize);
            if (cellBuf != null)
            {
                embeddedCount++;
                BlitCellWithPadding(cellBuf, CellSize, atlasPixels, AtlasSize, ox, oy);
            }
            else
            {
                PaintProceduralCellIntoAtlas(atlasPixels, AtlasSize, CellSize, ox, oy, c);
            }
        }

        var tex = new Texture2D(AtlasSize, AtlasSize, TextureFormat.RGBA32, true)
        {
            name = "RPR_BloodAtlas1024",
            wrapMode = TextureWrapMode.Clamp,
            filterMode = FilterMode.Bilinear,
            anisoLevel = 4,
            hideFlags = HideFlags.DontUnloadUnusedAsset
        };

        Il2CppStructArray<Color32> upload = new Il2CppStructArray<Color32>(atlasPixels.Length);
        for (int i = 0; i < atlasPixels.Length; i++)
            upload[i] = atlasPixels[i];

        tex.SetPixels32(upload);
        // Generate mipmaps for crisp Quest VR distance filtering and drop CPU pixel copy immediately
        tex.Apply(updateMipmaps: true, makeNoLongerReadable: true);
        return tex;
    }

    private static Color32[] TryDecodeEmbeddedToBuffer(string fileSuffix, int targetSize)
    {
        Texture2D raw = TryLoadEmbeddedRawTexture(fileSuffix, "RPR_TempDecode", makeNoLongerReadable: false);
        if (raw == null)
            return null;

        try
        {
            int w = raw.width;
            int h = raw.height;
            Il2CppStructArray<Color32> src = raw.GetPixels32();
            if (src == null || src.Length < w * h)
                return null;

            var dst = new Color32[targetSize * targetSize];
            float invScaleX = w / (float)targetSize;
            float invScaleY = h / (float)targetSize;

            for (int y = 0; y < targetSize; y++)
            {
                float sy = (y + 0.5f) * invScaleY - 0.5f;
                int y0 = Mathf.Clamp((int)MathF.Floor(sy), 0, h - 1);
                int y1 = Mathf.Clamp(y0 + 1, 0, h - 1);
                float fy = sy - y0;

                for (int x = 0; x < targetSize; x++)
                {
                    float sx = (x + 0.5f) * invScaleX - 0.5f;
                    int x0 = Mathf.Clamp((int)MathF.Floor(sx), 0, w - 1);
                    int x1 = Mathf.Clamp(x0 + 1, 0, w - 1);
                    float fx = sx - x0;

                    Color32 c00 = src[y0 * w + x0];
                    Color32 c10 = src[y0 * w + x1];
                    Color32 c01 = src[y1 * w + x0];
                    Color32 c11 = src[y1 * w + x1];

                    float r = Bilerp(c00.r, c10.r, c01.r, c11.r, fx, fy);
                    float g = Bilerp(c00.g, c10.g, c01.g, c11.g, fx, fy);
                    float b = Bilerp(c00.b, c10.b, c01.b, c11.b, fx, fy);
                    float a = Bilerp(c00.a, c10.a, c01.a, c11.a, fx, fy);

                    dst[y * targetSize + x] = new Color32(ToByte(r / 255f), ToByte(g / 255f), ToByte(b / 255f), ToByte(a / 255f));
                }
            }

            return dst;
        }
        catch
        {
            return null;
        }
        finally
        {
            Object.Destroy(raw);
        }
    }

    private static void BlitCellWithPadding(Color32[] src, int cellSize, Color32[] atlas, int atlasSize, int ox, int oy)
    {
        const int clearMargin = 2;
        for (int y = 0; y < cellSize; y++)
        {
            int dstRow = (oy + y) * atlasSize + ox;
            int srcRow = y * cellSize;
            bool borderY = y < clearMargin || y >= cellSize - clearMargin;
            for (int x = 0; x < cellSize; x++)
            {
                if (borderY || x < clearMargin || x >= cellSize - clearMargin)
                {
                    atlas[dstRow + x] = default;
                }
                else
                {
                    atlas[dstRow + x] = src[srcRow + x];
                }
            }
        }
    }

    private static Texture2D TryLoadEmbeddedDropletTexture()
    {
        Texture2D raw = TryLoadEmbeddedRawTexture("blood_drop.png", "RPR_BloodDrop", makeNoLongerReadable: false);
        if (raw == null)
            return null;

        try
        {
            // Re-upload with mipmaps + non-readable for Quest GPU memory efficiency
            raw.wrapMode = TextureWrapMode.Clamp;
            raw.filterMode = FilterMode.Bilinear;
            raw.Apply(updateMipmaps: true, makeNoLongerReadable: true);
            return raw;
        }
        catch
        {
            return raw;
        }
    }

    private static Texture2D TryLoadEmbeddedRawTexture(string fileSuffix, string textureName, bool makeNoLongerReadable = true)
    {
        try
        {
            Assembly asm = Assembly.GetExecutingAssembly();
            string[] names = asm.GetManifestResourceNames();
            string matched = null;
            for (int i = 0; i < names.Length; i++)
            {
                if (names[i].EndsWith(fileSuffix, StringComparison.OrdinalIgnoreCase))
                {
                    matched = names[i];
                    break;
                }
            }

            if (matched == null)
                return null;

            using Stream stream = asm.GetManifestResourceStream(matched);
            if (stream == null)
                return null;

            using var ms = new MemoryStream((int)(stream.Length > 0 ? stream.Length : 16384));
            stream.CopyTo(ms);
            byte[] bytes = ms.ToArray();
            if (bytes.Length < 16)
                return null;

            var tex = new Texture2D(2, 2, TextureFormat.RGBA32, true)
            {
                name = textureName,
                filterMode = FilterMode.Bilinear,
                wrapMode = TextureWrapMode.Clamp,
                hideFlags = HideFlags.DontUnloadUnusedAsset
            };

            Il2CppStructArray<byte> upload = bytes;
            bool ok = ImageConversion.LoadImage(tex, upload, makeNoLongerReadable);
            if (!ok || tex.width <= 2 || tex.height <= 2)
            {
                Object.Destroy(tex);
                return null;
            }

            return tex;
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[RPR] Failed loading embedded texture {fileSuffix}: {ex.Message}");
            return null;
        }
    }

    private static Material BuildBestMaterial(
        string name,
        string[] shaderPriority,
        Dictionary<string, Material> sceneMats,
        Texture2D tex,
        int renderQueue,
        Color tint,
        out bool isLit)
    {
        isLit = false;

        for (int i = 0; i < shaderPriority.Length; i++)
        {
            string shaderName = shaderPriority[i];
            Material mat = TryCreateMaterialFromShader(name, shaderName, sceneMats);
            if (mat == null)
                continue;

            ConfigureMaterial(mat, tex, renderQueue, tint);
            isLit = IsLitShader(mat.shader);
            return mat;
        }

        // Last resort: clone any non-banned transparent scene material
        foreach (KeyValuePair<string, Material> kv in sceneMats)
        {
            if (kv.Value == null || IsBannedShader(kv.Key))
                continue;
            if (kv.Value.renderQueue < 2500)
                continue;

            var fallback = new Material(kv.Value)
            {
                name = name,
                hideFlags = HideFlags.DontUnloadUnusedAsset
            };
            ConfigureMaterial(fallback, tex, renderQueue, tint);
            isLit = IsLitShader(fallback.shader);
            return fallback;
        }

        Shader lastShader = FindFallbackAlphaShader();
        if (lastShader == null)
            return null;

        var basic = new Material(lastShader)
        {
            name = name,
            hideFlags = HideFlags.DontUnloadUnusedAsset
        };
        ConfigureMaterial(basic, tex, renderQueue, tint);
        isLit = false;
        return basic;
    }

    private static Material TryCreateMaterialFromShader(string name, string shaderName, Dictionary<string, Material> sceneMats)
    {
        if (sceneMats.TryGetValue(shaderName, out Material liveMat) && liveMat != null)
        {
            var cloned = new Material(liveMat)
            {
                name = name,
                hideFlags = HideFlags.DontUnloadUnusedAsset
            };
            if (IsMaterialHealthy(cloned))
                return cloned;
            Object.Destroy(cloned);
        }

        Shader s = Shader.Find(shaderName);
        if (s == null || !s.isSupported)
            return null;

        var created = new Material(s)
        {
            name = name,
            hideFlags = HideFlags.DontUnloadUnusedAsset
        };
        return created;
    }

    private static void ConfigureMaterial(Material mat, Texture2D tex, int renderQueue, Color tint)
    {
        if (mat == null)
            return;

        for (int i = 0; i < DisabledKeywords.Length; i++)
        {
            try { mat.DisableKeyword(DisabledKeywords[i]); } catch { }
        }

        try
        {
            mat.EnableKeyword("_SURFACE_TYPE_TRANSPARENT");
            mat.SetOverrideTag("RenderType", "Transparent");
        }
        catch { }

        SetFloatSafe(mat, "_Surface", 1f);
        SetFloatSafe(mat, "_Blend", 0f);
        SetFloatSafe(mat, "_BlendOp", 0f);
        SetFloatSafe(mat, "_SrcBlend", (float)BlendMode.SrcAlpha);
        SetFloatSafe(mat, "_DstBlend", (float)BlendMode.OneMinusSrcAlpha);
        SetFloatSafe(mat, "_SrcBlendAlpha", (float)BlendMode.One);
        SetFloatSafe(mat, "_DstBlendAlpha", (float)BlendMode.OneMinusSrcAlpha);
        SetFloatSafe(mat, "_ZWrite", 0f);
        SetFloatSafe(mat, "_AlphaClip", 0f);
        SetFloatSafe(mat, "_Cull", 0f);

        // Configure shader properties dynamically (handles SLZ/Lit MAS Transparent + URP + Sprites cleanly)
        Shader shader = mat.shader;
        int propCount = 0;
        try { propCount = shader != null ? shader.GetPropertyCount() : 0; } catch { }

        bool setMainTex = false;
        for (int p = 0; p < propCount; p++)
        {
            string propName;
            ShaderPropertyType propType;
            try
            {
                propName = shader.GetPropertyName(p);
                propType = shader.GetPropertyType(p);
            }
            catch { continue; }

            string lower = propName.ToLowerInvariant();
            if (propType == ShaderPropertyType.Texture)
            {
                if (IsMainTexName(lower))
                {
                    if (tex != null)
                        mat.SetTexture(propName, tex);
                    mat.SetTextureScale(propName, Vector2.one);
                    mat.SetTextureOffset(propName, Vector2.zero);
                    setMainTex = true;
                }
                else if (lower.Contains("mas") || lower.Contains("metallicsmooth") || lower.Contains("metallicgloss"))
                {
                    if (WetMasTexture != null)
                        mat.SetTexture(propName, WetMasTexture);
                }
                else
                {
                    mat.SetTexture(propName, null);
                }
            }
            else if (propType == ShaderPropertyType.Color)
            {
                if (lower.Contains("emiss"))
                    mat.SetColor(propName, Color.black);
                else if (lower == "_basecolor" || lower == "_color" || lower == "_tintcolor" || lower == "_maincolor")
                    mat.SetColor(propName, tint);
            }
            else if (propType == ShaderPropertyType.Float || propType == ShaderPropertyType.Range)
            {
                if (lower.Contains("parallax") || lower.Contains("height") || lower.Contains("distort")
                    || lower.Contains("soft") || lower.Contains("fade") || lower.Contains("emiss")
                    || lower.Contains("flipbook") || lower.Contains("metal")
                    || lower.Contains("bumpscale") || lower.Contains("normalstrength"))
                {
                    mat.SetFloat(propName, 0f);
                }
                else if (lower.Contains("smooth") || lower.Contains("gloss"))
                {
                    // Glossy wet liquid blood sheen on lit SLZ shaders
                    mat.SetFloat(propName, 0.84f);
                }
            }
        }

        if (!setMainTex && tex != null)
        {
            if (mat.HasProperty("_BaseMap")) { mat.SetTexture("_BaseMap", tex); setMainTex = true; }
            if (mat.HasProperty("_MainTex")) { mat.SetTexture("_MainTex", tex); setMainTex = true; }
            if (!setMainTex) mat.mainTexture = tex;
        }

        if (mat.HasProperty("_BaseColor")) mat.SetColor("_BaseColor", tint);
        if (mat.HasProperty("_Color")) mat.SetColor("_Color", tint);

        mat.renderQueue = renderQueue;
        mat.enableInstancing = true;
    }

    private static Texture2D BuildWetMasTexture()
    {
        // R=0 (non-metallic), G=255 (unused/AO=1), B=225 (high glossy smoothness), A=225
        var tex = new Texture2D(4, 4, TextureFormat.RGBA32, false, true)
        {
            name = "RPR_BloodWetMAS",
            hideFlags = HideFlags.DontUnloadUnusedAsset
        };
        var px = new Il2CppStructArray<Color32>(16);
        var wet = new Color32(0, 255, 225, 225);
        for (int i = 0; i < 16; i++) px[i] = wet;
        tex.SetPixels32(px);
        tex.Apply(false, true);
        return tex;
    }

    private static Dictionary<string, Material> IndexSceneMaterialsByShader()
    {
        var map = new Dictionary<string, Material>(StringComparer.Ordinal);
        try
        {
            Il2CppArrayBase<Material> all = Resources.FindObjectsOfTypeAll<Material>();
            if (all == null)
                return map;

            for (int i = 0; i < all.Length; i++)
            {
                Material m = all[i];
                if (m == null)
                    continue;
                try
                {
                    Shader sh = m.shader;
                    if (sh == null || !sh.isSupported)
                        continue;
                    string sName = sh.name;
                    if (!string.IsNullOrEmpty(sName) && !map.ContainsKey(sName))
                        map[sName] = m;
                }
                catch { }
            }
        }
        catch { }
        return map;
    }

    private static bool IsMaterialHealthy(Material m)
    {
        try
        {
            if (m == null) return false;
            Shader s = m.shader;
            if (s == null || !s.isSupported) return false;
            string n = s.name;
            return !string.IsNullOrEmpty(n) && !n.Contains("InternalErrorShader", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static bool IsLitShader(Shader s)
    {
        if (s == null) return false;
        string lower = (s.name ?? string.Empty).ToLowerInvariant();
        return (lower.Contains("lit") && !lower.Contains("unlit")) || lower.Contains("decal") || lower.Contains("mas");
    }

    private static bool IsBannedShader(string shaderName)
    {
        string lower = (shaderName ?? string.Empty).ToLowerInvariant();
        for (int i = 0; i < BannedShaderTokens.Length; i++)
        {
            if (lower.Contains(BannedShaderTokens[i]))
                return true;
        }
        return false;
    }

    private static bool IsMainTexName(string lower)
    {
        return lower == "_basemap"
            || lower == "_maintex"
            || lower == "_albedo"
            || lower == "_albedomap"
            || lower == "_basecolormap"
            || lower == "_decaltex"
            || lower == "_decalmap"
            || lower == "_basetex";
    }

    private static void SetFloatSafe(Material mat, string prop, float val)
    {
        if (mat.HasProperty(prop))
            mat.SetFloat(prop, val);
    }

    internal static Shader FindBestAlphaShader()
    {
        return FindFallbackAlphaShader();
    }

    internal static void TryConfigureTransparent(Material mat, int renderQueue)
    {
        if (mat == null)
            return;

        Texture2D existingTex = mat.mainTexture != null ? mat.mainTexture.TryCast<Texture2D>() : null;
        ConfigureMaterial(mat, existingTex, renderQueue, mat.color);
    }

    private static Shader FindFallbackAlphaShader()
    {
        string[] candidates =
        {
            "Universal Render Pipeline/Particles/Unlit",
            "Particles/Standard Unlit",
            "Sprites/Default",
            "Unlit/Transparent",
            "Standard"
        };
        for (int i = 0; i < candidates.Length; i++)
        {
            Shader s = Shader.Find(candidates[i]);
            if (s != null) return s;
        }
        return null;
    }

    // -------------------------------------------------------------------------
    // High-detail procedural fallbacks (harmonic splashes + meniscus rim shading)
    // -------------------------------------------------------------------------

    private static Texture2D BuildProceduralCellTexture(int cellIndex, int size)
    {
        var buf = new Color32[size * size];
        PaintProceduralCellIntoAtlas(buf, size, size, 0, 0, cellIndex);
        var tex = new Texture2D(size, size, TextureFormat.RGBA32, true)
        {
            name = $"RPR_ProcCell_{cellIndex}",
            filterMode = FilterMode.Bilinear,
            wrapMode = TextureWrapMode.Clamp,
            anisoLevel = 4,
            hideFlags = HideFlags.DontUnloadUnusedAsset
        };
        var upload = new Il2CppStructArray<Color32>(buf.Length);
        for (int i = 0; i < buf.Length; i++) upload[i] = buf[i];
        tex.SetPixels32(upload);
        tex.Apply(true, true);
        return tex;
    }

    private static void PaintProceduralCellIntoAtlas(Color32[] buf, int atlasSize, int cellSize, int ox, int oy, int cellIndex)
    {
        switch (cellIndex & 3)
        {
            case 0: DrawImpactBurstCell(buf, atlasSize, cellSize, ox, oy, 1337); break;
            case 1: DrawBloodPoolCell(buf, atlasSize, cellSize, ox, oy, 4201); break;
            case 2: DrawSprayFanCell(buf, atlasSize, cellSize, ox, oy, 7919); break;
            default: DrawDripStreakCell(buf, atlasSize, cellSize, ox, oy, 9157); break;
        }
    }

    private static void DrawImpactBurstCell(Color32[] buf, int atlasSize, int cellSize, int ox, int oy, int seed)
    {
        float half = (cellSize - 1) * 0.5f;
        float invHalf = 1f / half;
        int s = seed;
        const float twoPi = 6.2831853f;

        const int spikeCount = 14;
        float[] spikeAngle = new float[spikeCount];
        float[] spikeLen = new float[spikeCount];
        float[] spikeInvW = new float[spikeCount];
        for (int i = 0; i < spikeCount; i++)
        {
            spikeAngle[i] = (i / (float)spikeCount) * twoPi + (NextFloat01(ref s) - 0.5f) * 0.34f;
            spikeLen[i] = 0.28f + NextFloat01(ref s) * 0.52f;
            spikeInvW[i] = 1f / ((0.045f + NextFloat01(ref s) * 0.095f) * 2.1f);
        }

        const int satCount = 16;
        float[] satX = new float[satCount];
        float[] satY = new float[satCount];
        float[] satR = new float[satCount];
        for (int i = 0; i < satCount; i++)
        {
            float a = NextFloat01(ref s) * twoPi;
            float d = 0.44f + NextFloat01(ref s) * 0.44f;
            satX[i] = MathF.Cos(a) * d;
            satY[i] = MathF.Sin(a) * d;
            satR[i] = 0.016f + NextFloat01(ref s) * 0.036f;
        }

        for (int y = 0; y < cellSize; y++)
        {
            float ny = (y - half) * invHalf;
            int rowBase = (oy + y) * atlasSize + ox;
            float fadeY = Clamp01((0.96f - Abs(ny)) * 22f);

            for (int x = 0; x < cellSize; x++)
            {
                float nx = (x - half) * invHalf;
                float n1 = Fbm2(nx * 4.2f, ny * 4.2f, seed + 11);
                float n2 = Fbm2(nx * 8.1f + 3.7f, ny * 8.1f - 1.9f, seed + 53);

                float wx = nx + (n1 - 0.5f) * 0.12f;
                float wy = ny + (n2 - 0.5f) * 0.12f;
                float r = MathF.Sqrt(wx * wx + wy * wy);
                float angle = MathF.Atan2(wy, wx);

                float coreRadius = 0.26f + n1 * 0.15f;
                for (int i = 0; i < spikeCount; i++)
                {
                    float da = Abs(angle - spikeAngle[i]);
                    if (da > 3.1415927f) da = twoPi - da;
                    float u = da * spikeInvW[i];
                    if (u < 1f)
                    {
                        float t = 1f - u;
                        float cand = 0.18f + t * t * t * spikeLen[i] * (0.72f + 0.52f * n2);
                        if (cand > coreRadius) coreRadius = cand;
                    }
                }

                float alpha = Clamp01((coreRadius - r) * 22f);
                for (int i = 0; i < satCount; i++)
                {
                    float dx = nx - satX[i];
                    float dy = ny - satY[i];
                    float dist = MathF.Sqrt(dx * dx + dy * dy);
                    float dotA = Clamp01((satR[i] - dist) * 42f);
                    if (dotA > alpha) alpha = dotA;
                }

                if (alpha <= 0.004f)
                    continue;

                float edgeSoft = Clamp01((0.96f - Abs(nx)) * 22f) * fadeY;
                float thickness = Clamp01(1f - r / (coreRadius > 0.08f ? coreRadius : 0.08f));
                // Meniscus dark rim + darker pooled interior + lively outer rim sheen
                float rimBand = Smooth(0.11f, 0f, Abs(coreRadius - r)) * alpha;
                float lum = (0.98f - 0.42f * MathF.Sqrt(thickness)) * (1f - 0.16f * rimBand);
                buf[rowBase + x] = ToBloodPixel(lum, alpha * edgeSoft);
            }
        }
    }

    private static void DrawBloodPoolCell(Color32[] buf, int atlasSize, int cellSize, int ox, int oy, int seed)
    {
        float half = (cellSize - 1) * 0.5f;
        float invHalf = 1f / half;
        int s = seed;
        const float twoPi = 6.2831853f;

        const int lobeCount = 5;
        float[] lx = new float[lobeCount];
        float[] ly = new float[lobeCount];
        float[] lr = new float[lobeCount];
        for (int i = 0; i < lobeCount; i++)
        {
            float a = (i / (float)lobeCount) * twoPi + NextFloat01(ref s) * 1.1f;
            float d = 0.16f + NextFloat01(ref s) * 0.22f;
            lx[i] = MathF.Cos(a) * d;
            ly[i] = MathF.Sin(a) * d;
            lr[i] = 0.28f + NextFloat01(ref s) * 0.16f;
        }

        for (int y = 0; y < cellSize; y++)
        {
            float ny = (y - half) * invHalf;
            int rowBase = (oy + y) * atlasSize + ox;
            float fadeY = Clamp01((0.96f - Abs(ny)) * 22f);

            for (int x = 0; x < cellSize; x++)
            {
                float nx = (x - half) * invHalf;
                if (nx * nx + ny * ny > 1.12f)
                    continue;

                float n1 = Fbm2(nx * 3.1f + 3.4f, ny * 3.1f, seed + 5);
                float n2 = Fbm2(nx * 6.0f - 2.1f, ny * 6.0f + 4.3f, seed + 41);

                float px = nx + (n1 - 0.5f) * 0.20f;
                float py = ny + (n2 - 0.5f) * 0.18f;

                float sdf = MathF.Sqrt(px * px + py * py) - 0.52f;
                for (int i = 0; i < lobeCount; i++)
                {
                    float dx = px - lx[i];
                    float dy = py - ly[i];
                    float di = MathF.Sqrt(dx * dx + dy * dy) - lr[i];
                    sdf = SmoothMin(sdf, di, 0.16f);
                }

                sdf += (n2 - 0.5f) * 0.08f;
                float alpha = Clamp01((-sdf) * 30f);
                if (alpha <= 0.004f)
                    continue;

                float depth = Clamp01((-sdf) * 2.5f);
                float rimSpec = Smooth(0.055f, 0f, Abs(sdf)) * 0.18f;
                float lum = 0.94f - 0.44f * MathF.Pow(depth, 0.65f) + rimSpec;
                float edgeSoft = Clamp01((0.96f - Abs(nx)) * 22f) * fadeY;
                buf[rowBase + x] = ToBloodPixel(lum, alpha * edgeSoft);
            }
        }
    }

    private static void DrawSprayFanCell(Color32[] buf, int atlasSize, int cellSize, int ox, int oy, int seed)
    {
        float half = (cellSize - 1) * 0.5f;
        float invHalf = 1f / half;
        int s = seed;
        const float twoPi = 6.2831853f;
        const float halfPi = 1.5707963f;

        const int tailCount = 12;
        float[] tAngle = new float[tailCount];
        float[] tLen = new float[tailCount];
        float[] tInvW = new float[tailCount];
        for (int i = 0; i < tailCount; i++)
        {
            float spread = (i / (float)(tailCount - 1) - 0.5f) * 1.35f + (NextFloat01(ref s) - 0.5f) * 0.16f;
            tAngle[i] = halfPi + spread;
            tLen[i] = 0.72f + NextFloat01(ref s) * 0.74f;
            tInvW[i] = 1f / ((0.038f + NextFloat01(ref s) * 0.064f) * 1.9f);
        }

        for (int y = 0; y < cellSize; y++)
        {
            float ny = (y - half) * invHalf;
            float oyLocal = ny + 0.64f;
            if (oyLocal < -0.34f)
                continue;

            int rowBase = (oy + y) * atlasSize + ox;
            float fadeY = Clamp01((0.96f - Abs(ny)) * 22f);

            for (int x = 0; x < cellSize; x++)
            {
                float nx = (x - half) * invHalf;
                float streaks = Fbm2(nx * 5.8f, ny * 2.4f, seed + 61);
                float px = nx + (streaks - 0.5f) * 0.12f;
                float py = oyLocal + (streaks - 0.5f) * 0.08f;

                float dist = MathF.Sqrt(px * px + py * py);
                float angle = MathF.Atan2(py, px);

                float maxReach = 0.24f + streaks * 0.18f;
                for (int i = 0; i < tailCount; i++)
                {
                    float da = Abs(angle - tAngle[i]);
                    if (da > 3.1415927f) da = twoPi - da;
                    float u = da * tInvW[i];
                    if (u < 1f)
                    {
                        float t = 1f - u;
                        float reach = 0.14f + t * t * t * tLen[i] * (0.72f + 0.54f * streaks);
                        if (reach > maxReach) maxReach = reach;
                    }
                }

                float alpha = Clamp01((maxReach - dist) * 18f);
                if (alpha <= 0.004f)
                    continue;

                float depth = Clamp01(1f - dist / (maxReach > 0.12f ? maxReach : 0.12f));
                float lum = 0.98f - 0.44f * depth;
                float edgeSoft = Clamp01((0.96f - Abs(nx)) * 22f) * fadeY;
                buf[rowBase + x] = ToBloodPixel(lum, alpha * edgeSoft);
            }
        }
    }

    private static void DrawDripStreakCell(Color32[] buf, int atlasSize, int cellSize, int ox, int oy, int seed)
    {
        float half = (cellSize - 1) * 0.5f;
        float invHalf = 1f / half;

        for (int y = 0; y < cellSize; y++)
        {
            float v = y / (float)(cellSize - 1);
            float sway = MathF.Sin(v * 9.738937f + 0.6f) * 0.08f
                       + (Fbm2(v * 3.8f, 1.3f, seed + 19) - 0.5f) * 0.14f;

            float baseWidth = 0.16f - 0.06f * v;
            if (v < 0.22f)
            {
                float beadY = (v - 0.10f) / 0.11f;
                float inside = 1f - beadY * beadY;
                float bulb = inside > 0f ? MathF.Sqrt(inside) : 0f;
                baseWidth = 0.06f + 0.26f * bulb;
            }

            float topFade = Clamp01((1f - v) * 9.0f);
            float bottomFade = Clamp01(v * 26f);
            int rowBase = (oy + y) * atlasSize + ox;

            for (int x = 0; x < cellSize; x++)
            {
                float nx = (x - half) * invHalf;
                float dist = Abs(nx - sway);
                float alpha = Clamp01((baseWidth - dist) * 32f) * topFade * bottomFade;
                if (alpha <= 0.004f)
                    continue;

                float edgeFrac = Clamp01(1f - dist / (baseWidth > 0.02f ? baseWidth : 0.02f));
                float lum = 0.96f - 0.30f * edgeFrac;
                buf[rowBase + x] = ToBloodPixel(lum, alpha);
            }
        }
    }

    private static Texture2D BuildLiquidDropletTexture(int size)
    {
        var buf = new Color32[size * size];
        float half = (size - 1) * 0.5f;
        float invHalf = 1f / half;

        for (int y = 0; y < size; y++)
        {
            float ny = (y - half) * invHalf;
            int rowBase = y * size;
            for (int x = 0; x < size; x++)
            {
                float nx = (x - half) * invHalf;
                float r = MathF.Sqrt(nx * nx + ny * ny);
                float alpha = 1f - Smooth(0.58f, 1.0f, r);
                if (alpha <= 0.004f)
                    continue;

                // Crisp glossy meniscus highlight on upper-left quadrant
                float dx = nx + 0.30f;
                float dy = ny - 0.35f;
                float sheen = Clamp01(1f - MathF.Sqrt(dx * dx + dy * dy) * 2.2f);
                float lum = MathF.Min(1f, 0.72f + 0.28f * sheen);
                buf[rowBase + x] = ToBloodPixel(lum, alpha);
            }
        }

        var tex = new Texture2D(size, size, TextureFormat.RGBA32, true)
        {
            name = "RPR_BloodDrop",
            filterMode = FilterMode.Bilinear,
            wrapMode = TextureWrapMode.Clamp,
            hideFlags = HideFlags.DontUnloadUnusedAsset
        };
        var upload = new Il2CppStructArray<Color32>(buf.Length);
        for (int i = 0; i < buf.Length; i++) upload[i] = buf[i];
        tex.SetPixels32(upload);
        tex.Apply(true, true);
        return tex;
    }

    private static Color32 ToBloodPixel(float lum, float alpha)
    {
        float cl = Clamp01(lum);
        return new Color32(
            ToByte(cl),
            ToByte(cl * 0.94f),
            ToByte(cl * 0.94f),
            ToByte(alpha));
    }

    private static float Bilerp(float c00, float c10, float c01, float c11, float fx, float fy)
    {
        float a = c00 + (c10 - c00) * fx;
        float b = c01 + (c11 - c01) * fx;
        return a + (b - a) * fy;
    }

    private static byte ToByte(float v)
    {
        if (v <= 0f) return 0;
        if (v >= 1f) return 255;
        return (byte)(v * 255f + 0.5f);
    }

    private static float Clamp01(float v) => v < 0f ? 0f : (v > 1f ? 1f : v);

    private static float Abs(float v) => v < 0f ? -v : v;

    private static float Smooth(float e0, float e1, float x)
    {
        float t = Clamp01((x - e0) / (e1 - e0));
        return t * t * (3f - 2f * t);
    }

    private static float SmoothMin(float a, float b, float k)
    {
        float h = Clamp01(0.5f + 0.5f * (b - a) / k);
        return (b + (a - b) * h) - k * h * (1f - h);
    }

    private static float Fbm2(float x, float y, int seed)
    {
        return 0.65f * ValueNoise(x, y, seed)
             + 0.35f * ValueNoise(x * 2.07f + 11.3f, y * 2.07f + 5.7f, seed + 31);
    }

    private static float ValueNoise(float x, float y, int seed)
    {
        int ix = x >= 0f ? (int)x : (int)x - 1;
        int iy = y >= 0f ? (int)y : (int)y - 1;
        float fx = x - ix;
        float fy = y - iy;
        float ux = fx * fx * (3f - 2f * fx);
        float uy = fy * fy * (3f - 2f * fy);

        float a = Hash01(ix, iy, seed);
        float b = Hash01(ix + 1, iy, seed);
        float c = Hash01(ix, iy + 1, seed);
        float d = Hash01(ix + 1, iy + 1, seed);

        float ab = a + (b - a) * ux;
        float cd = c + (d - c) * ux;
        return ab + (cd - ab) * uy;
    }

    private static float Hash01(int x, int y, int seed)
    {
        unchecked
        {
            int h = x * 374761393 + y * 668265263 + seed * 1442695041;
            h = (h ^ (h >> 13)) * 1274126177;
            h ^= h >> 16;
            return (h & 0x7FFFFFFF) * (1f / 2147483647f);
        }
    }

    private static float NextFloat01(ref int state)
    {
        unchecked
        {
            state = state * 1664525 + 1013904223;
            return ((state >> 8) & 0xFFFF) * (1f / 65535f);
        }
    }
}
