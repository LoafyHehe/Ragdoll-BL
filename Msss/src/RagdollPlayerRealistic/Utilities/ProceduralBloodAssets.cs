using UnityEngine;

namespace RagdollPlayerRealistic;

/// <summary>
/// Generates a compact 128x128 2x2 procedural blood atlas and URP-safe vertex-color materials
/// in ~1ms on first level load (zero external asset bundles, zero pink shaders on Quest/PCVR).
/// Atlas cells:
///   0 (0,0): Irregular impact splatter + satellite drops
///   1 (1,0): Scalloped expanding pool blob
///   2 (0,1): Elongated directional spray smear
///   3 (1,1): Vertical wall drip streak + rounded bottom bead
/// </summary>
public static class ProceduralBloodAssets
{
    public const int AtlasSize = 128;
    public const int CellSize = 64;

    // Arterial (bright oxygenated), Venous (dark maroon), and Dried (aged burgundy-brown)
    public static readonly Color ArterialColor = new Color(0.68f, 0.032f, 0.025f, 0.94f);
    public static readonly Color VenousColor = new Color(0.36f, 0.015f, 0.016f, 0.95f);
    public static readonly Color DriedColor = new Color(0.16f, 0.012f, 0.011f, 0.88f);

    public static Texture2D SplatterAtlas { get; private set; }
    public static Texture2D DropletTexture { get; private set; }
    public static Material DecalMaterial { get; private set; }
    public static Material ParticleMaterial { get; private set; }

    private static bool _initialized;

    public static Color SampleWetColor(float oxygenation)
    {
        return Color.Lerp(VenousColor, ArterialColor, Mathf.Clamp01(oxygenation));
    }

    public static Color32 EvaluateAgedColor(Color wetColor, float alpha, float age01)
    {
        // Smoothly darken and dull fresh wet blood toward dried burgundy over time
        float dryBlend = age01 * age01;
        float r = Mathf.Lerp(wetColor.r, DriedColor.r, dryBlend);
        float g = Mathf.Lerp(wetColor.g, DriedColor.g, dryBlend);
        float b = Mathf.Lerp(wetColor.b, DriedColor.b, dryBlend);
        float a = Mathf.Clamp01(alpha * Mathf.Lerp(1.0f, 0.78f, dryBlend));
        return new Color32(
            (byte)Mathf.Clamp(Mathf.RoundToInt(r * 255f), 0, 255),
            (byte)Mathf.Clamp(Mathf.RoundToInt(g * 255f), 0, 255),
            (byte)Mathf.Clamp(Mathf.RoundToInt(b * 255f), 0, 255),
            (byte)Mathf.Clamp(Mathf.RoundToInt(a * 255f), 0, 255));
    }

    /// <summary>
    /// Returns inset UVs (minX, minY, maxX, maxY) for one cell of the 2x2 atlas to prevent mip/bilinear bleed.
    /// </summary>
    public static Vector4 GetCellUvRect(int cellIndex)
    {
        int col = cellIndex & 1;
        int row = (cellIndex >> 1) & 1;
        const float pad = 1.5f / AtlasSize;
        float u0 = col * 0.5f + pad;
        float v0 = row * 0.5f + pad;
        float u1 = (col + 1) * 0.5f - pad;
        float v1 = (row + 1) * 0.5f - pad;
        return new Vector4(u0, v0, u1, v1);
    }

    public static void EnsureInitialized()
    {
        if (_initialized && DecalMaterial != null && ParticleMaterial != null && SplatterAtlas != null)
            return;

        SplatterAtlas = BuildBloodAtlas();
        DropletTexture = BuildSoftDropletTexture(16);

        Shader decalShader = FindBestAlphaShader();
        DecalMaterial = new Material(decalShader)
        {
            name = "RPR_BloodAtlas_Mat",
            mainTexture = SplatterAtlas,
            // White base color so per-quad vertex colors control arterial/venous/dried tint in 1 draw call
            color = Color.white
        };
        TryConfigureTransparent(DecalMaterial, renderQueue: 2995);

        Shader particleShader = FindBestAlphaShader();
        ParticleMaterial = new Material(particleShader)
        {
            name = "RPR_BloodParticle_Mat",
            mainTexture = DropletTexture,
            color = Color.white
        };
        TryConfigureTransparent(ParticleMaterial, renderQueue: 3005);

        _initialized = true;
    }

    public static void Dispose()
    {
        if (DecalMaterial != null) { Object.Destroy(DecalMaterial); DecalMaterial = null; }
        if (ParticleMaterial != null) { Object.Destroy(ParticleMaterial); ParticleMaterial = null; }
        if (SplatterAtlas != null) { Object.Destroy(SplatterAtlas); SplatterAtlas = null; }
        if (DropletTexture != null) { Object.Destroy(DropletTexture); DropletTexture = null; }
        _initialized = false;
    }

    private static Shader FindBestAlphaShader()
    {
        string[] candidates =
        {
            "Sprites/Default",
            "Universal Render Pipeline/Particles/Unlit",
            "Particles/Standard Unlit",
            "Legacy Shaders/Particles/Alpha Blended",
            "Unlit/Transparent",
            "Unlit/Color"
        };

        for (int i = 0; i < candidates.Length; i++)
        {
            Shader s = Shader.Find(candidates[i]);
            if (s != null)
                return s;
        }

        return Shader.Find("Standard");
    }

    private static void TryConfigureTransparent(Material mat, int renderQueue)
    {
        if (mat == null) return;
        mat.renderQueue = renderQueue;
        if (mat.HasProperty("_BaseMap")) mat.SetTexture("_BaseMap", mat.mainTexture);
        if (mat.HasProperty("_BaseColor")) mat.SetColor("_BaseColor", Color.white);
        if (mat.HasProperty("_Color")) mat.SetColor("_Color", Color.white);
        if (mat.HasProperty("_Surface")) mat.SetFloat("_Surface", 1f);
        if (mat.HasProperty("_Cull")) mat.SetFloat("_Cull", 0f);
    }

    private static Texture2D BuildBloodAtlas()
    {
        var tex = new Texture2D(AtlasSize, AtlasSize, TextureFormat.RGBA32, false)
        {
            name = "RPR_BloodAtlas",
            filterMode = FilterMode.Bilinear,
            wrapMode = TextureWrapMode.Clamp
        };

        DrawSplatterCell(tex, ox: 0, oy: 0, seed: 1337, lobes: 7, satCount: 8, baseRadius: 0.46f, stretchY: 1.0f);
        DrawSplatterCell(tex, ox: CellSize, oy: 0, seed: 4201, lobes: 9, satCount: 3, baseRadius: 0.60f, stretchY: 1.0f);
        DrawSplatterCell(tex, ox: 0, oy: CellSize, seed: 7919, lobes: 5, satCount: 10, baseRadius: 0.40f, stretchY: 1.85f);
        DrawDripStreakCell(tex, ox: CellSize, oy: CellSize);

        // Upload to GPU & free CPU-side buffer immediately for Quest memory efficiency
        tex.Apply(false, true);
        return tex;
    }

    private static void DrawSplatterCell(
        Texture2D tex,
        int ox,
        int oy,
        int seed,
        int lobes,
        int satCount,
        float baseRadius,
        float stretchY)
    {
        float half = (CellSize - 1) * 0.5f;
        float invHalf = 1f / half;

        int s = seed;
        float[] lobeAngles = new float[lobes];
        float[] lobeAmp = new float[lobes];
        for (int i = 0; i < lobes; i++)
        {
            lobeAngles[i] = (i / (float)lobes) * Mathf.PI * 2f + NextFloat01(ref s) * 0.48f;
            lobeAmp[i] = 0.08f + NextFloat01(ref s) * 0.24f;
        }

        Vector2[] satPos = new Vector2[satCount];
        float[] satRad = new float[satCount];
        for (int i = 0; i < satCount; i++)
        {
            float a = NextFloat01(ref s) * Mathf.PI * 2f;
            float d = baseRadius + 0.14f + NextFloat01(ref s) * 0.28f;
            satPos[i] = new Vector2(Mathf.Cos(a) * d / Mathf.Lerp(1f, 1.45f, stretchY - 1f), Mathf.Sin(a) * d);
            satRad[i] = 0.04f + NextFloat01(ref s) * 0.068f;
        }

        for (int y = 0; y < CellSize; y++)
        {
            float ny = (y - half) * invHalf;
            for (int x = 0; x < CellSize; x++)
            {
                float nx = (x - half) * invHalf * stretchY;
                float r = Mathf.Sqrt(nx * nx + ny * ny);
                float angle = Mathf.Atan2(ny, nx);

                float edge = baseRadius;
                for (int i = 0; i < lobes; i++)
                {
                    float wave = Mathf.Cos((angle - lobeAngles[i]) * (1 + (i & 1)));
                    if (wave > 0f)
                        edge += wave * wave * lobeAmp[i];
                }

                float alpha = Mathf.Clamp01((edge - r) * 9.0f);

                for (int i = 0; i < satCount; i++)
                {
                    float dx = (x - half) * invHalf - satPos[i].x;
                    float dy = ny - satPos[i].y;
                    float sd = Mathf.Sqrt(dx * dx + dy * dy);
                    float sa = Mathf.Clamp01((satRad[i] - sd) * 22f);
                    if (sa > alpha) alpha = sa;
                }

                // Store grayscale luminance so vertex colors tint arterial/venous/dried cleanly
                float rimFactor = Mathf.Clamp01(r / Mathf.Max(edge, 0.01f));
                float lum = Mathf.Lerp(0.68f, 1.0f, rimFactor);
                tex.SetPixel(ox + x, oy + y, new Color(lum, lum * 0.94f, lum * 0.94f, alpha));
            }
        }
    }

    private static void DrawDripStreakCell(Texture2D tex, int ox, int oy)
    {
        float half = (CellSize - 1) * 0.5f;
        float invHalf = 1f / half;

        for (int y = 0; y < CellSize; y++)
        {
            // v = 0 at bottom tip (thick bead), v = 1 at top origin (thin trail)
            float v = y / (float)(CellSize - 1);
            float nxWidth = Mathf.Lerp(0.24f, 0.13f, v);
            if (v < 0.22f)
            {
                float beadT = 1f - Mathf.Abs((v - 0.11f) / 0.11f);
                nxWidth = Mathf.Lerp(0.08f, 0.36f, Mathf.Sqrt(Mathf.Clamp01(beadT)));
            }

            // Subtle organic edge taper at the very top
            float topFade = Mathf.Clamp01((1f - v) * 8.0f);

            for (int x = 0; x < CellSize; x++)
            {
                float nx = Mathf.Abs((x - half) * invHalf);
                float alpha = Mathf.Clamp01((nxWidth - nx) * 14f) * topFade;
                float lum = v < 0.24f ? Mathf.Lerp(0.58f, 0.88f, nx / Mathf.Max(nxWidth, 0.01f)) : 0.92f;
                tex.SetPixel(ox + x, oy + y, new Color(lum, lum * 0.92f, lum * 0.92f, alpha));
            }
        }
    }

    private static Texture2D BuildSoftDropletTexture(int size)
    {
        var tex = new Texture2D(size, size, TextureFormat.RGBA32, false)
        {
            name = "RPR_BloodDrop",
            filterMode = FilterMode.Bilinear,
            wrapMode = TextureWrapMode.Clamp
        };

        float half = (size - 1) * 0.5f;
        float invHalf = 1f / half;

        for (int y = 0; y < size; y++)
        {
            float ny = (y - half) * invHalf;
            for (int x = 0; x < size; x++)
            {
                float nx = (x - half) * invHalf;
                float r = Mathf.Sqrt(nx * nx + ny * ny);
                float alpha = Mathf.Clamp01((0.92f - r) * 4.5f);
                tex.SetPixel(x, y, new Color(1f, 0.94f, 0.94f, alpha));
            }
        }

        tex.Apply(false, true);
        return tex;
    }

    private static float NextFloat01(ref int state)
    {
        state = state * 1664525 + 1013904223;
        return ((state >> 8) & 0xFFFF) / 65535f;
    }
}
