using System.IO;
using System.Reflection;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using MelonLoader;
using UnityEngine;

namespace RagdollPlayerRealistic;

/// <summary>
/// Real photorealistic 2x2 blood splatter atlas loader (512x512 embedded PNG, Quest standalone).
/// Loads embedded PNGs directly from RagdollBL.dll via ImageConversion.LoadImage for instant
/// zero-freeze init and crisp photographic detail, falling back to fast procedural generation
/// only if an embedded resource is ever unavailable.
/// Atlas cells (Unity UV layout):
///   0 (0,0): Photorealistic radial impact burst with sharp cast-off spikes &amp; satellite drops
///   1 (1,0): Thick glossy wet blood pool with meniscus rim highlight &amp; satellite beads
///   2 (0,1): Directional arterial spray fan with fine mist &amp; stretched comet streaks (+V)
///   3 (1,1): Glossy meandering wall drip rivulets ending in teardrop beads (faded top edge)
/// </summary>
public static class ProceduralBloodAssets
{
    public const int DefaultAtlasSize = 512;

    public static int CurrentAtlasSize { get; private set; } = DefaultAtlasSize;

    // Rich, high-contrast real blood palette calibrated for our bright tintable PNG atlas:
    // Arterial (bright oxygenated crimson), Venous (deep maroon-oxblood), Dried (dark burgundy-brown)
    public static readonly Color ArterialColor = new Color(0.84f, 0.042f, 0.034f, 0.96f);
    public static readonly Color VenousColor = new Color(0.42f, 0.018f, 0.020f, 0.97f);
    public static readonly Color DriedColor = new Color(0.18f, 0.015f, 0.014f, 0.90f);

    public static Texture2D SplatterAtlas { get; private set; }
    public static Texture2D DropletTexture { get; private set; }
    public static Material DecalMaterial { get; private set; }
    public static Material ParticleMaterial { get; private set; }

    private static bool _initialized;

    public static Color SampleWetColor(float oxygenation)
    {
        return Color.Lerp(VenousColor, ArterialColor, Clamp01(oxygenation));
    }

    public static Color32 EvaluateAgedColor(Color wetColor, float alpha, float age01)
    {
        float dryBlend = age01 * age01;
        float r = wetColor.r + (DriedColor.r - wetColor.r) * dryBlend;
        float g = wetColor.g + (DriedColor.g - wetColor.g) * dryBlend;
        float b = wetColor.b + (DriedColor.b - wetColor.b) * dryBlend;
        float a = Clamp01(alpha * (1.0f - 0.20f * dryBlend));
        return new Color32(
            ToByte(r),
            ToByte(g),
            ToByte(b),
            ToByte(a));
    }

    /// <summary>
    /// Returns inset UVs (minX, minY, maxX, maxY) for one cell of the 2x2 atlas to prevent mip/bilinear bleed.
    /// </summary>
    public static Vector4 GetCellUvRect(int cellIndex)
    {
        int col = cellIndex & 1;
        int row = (cellIndex >> 1) & 1;
        float pad = 4.0f / (CurrentAtlasSize > 64 ? CurrentAtlasSize : 64);
        float u0 = col * 0.5f + pad;
        float v0 = row * 0.5f + pad;
        float u1 = (col + 1) * 0.5f - pad;
        float v1 = (row + 1) * 0.5f - pad;
        return new Vector4(u0, v0, u1, v1);
    }

    public static void EnsureInitialized()
    {
        EnsureInitialized(CurrentAtlasSize);
    }

    public static void EnsureInitialized(int atlasSize)
    {
        if (_initialized &&
            DecalMaterial != null &&
            ParticleMaterial != null &&
            SplatterAtlas != null &&
            DropletTexture != null)
        {
            return;
        }

        Dispose();
        int fallbackSize = atlasSize >= 384 ? 512 : 256;

        try
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();

            bool embeddedAtlas = false;
            SplatterAtlas = TryLoadEmbeddedTexture("blood_atlas.png", "RPR_BloodAtlas");
            if (SplatterAtlas != null)
            {
                embeddedAtlas = true;
                CurrentAtlasSize = SplatterAtlas.width > 0 ? SplatterAtlas.width : DefaultAtlasSize;
            }
            else
            {
                CurrentAtlasSize = fallbackSize;
                SplatterAtlas = BuildBloodAtlas(fallbackSize);
            }

            DropletTexture = TryLoadEmbeddedTexture("blood_drop.png", "RPR_BloodDrop")
                ?? BuildLiquidDropletTexture(48);

            Shader decalShader = FindBestAlphaShader();
            DecalMaterial = new Material(decalShader)
            {
                name = "RPR_BloodAtlas_Mat",
                mainTexture = SplatterAtlas,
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
            sw.Stop();
            string srcLabel = embeddedAtlas ? "embedded-PNG" : "procedural-fallback";
            MelonLogger.Msg($"[RPR] Blood atlas ready ({CurrentAtlasSize}x{CurrentAtlasSize}, {srcLabel}, shader={decalShader?.name ?? "null"}) in {sw.ElapsedMilliseconds}ms.");
        }
        catch (System.Exception ex)
        {
            MelonLogger.Error($"[RPR] Blood asset init failed: {ex}");
            _initialized = false;
        }
    }

    private static Texture2D TryLoadEmbeddedTexture(string fileSuffix, string textureName)
    {
        try
        {
            Assembly asm = Assembly.GetExecutingAssembly();
            string[] names = asm.GetManifestResourceNames();
            string matched = null;
            for (int i = 0; i < names.Length; i++)
            {
                if (names[i].EndsWith(fileSuffix, System.StringComparison.OrdinalIgnoreCase))
                {
                    matched = names[i];
                    break;
                }
            }

            if (matched == null)
            {
                MelonLogger.Warning($"[RPR] Embedded texture not found: {fileSuffix}");
                return null;
            }

            using Stream stream = asm.GetManifestResourceStream(matched);
            if (stream == null)
                return null;

            using var ms = new MemoryStream((int)(stream.Length > 0 ? stream.Length : 16384));
            stream.CopyTo(ms);
            byte[] bytes = ms.ToArray();
            if (bytes.Length < 16)
                return null;

            var tex = new Texture2D(2, 2, TextureFormat.RGBA32, false)
            {
                name = textureName,
                filterMode = FilterMode.Bilinear,
                wrapMode = TextureWrapMode.Clamp
            };

            // Keep markNonReadable=false for Quest Vulkan driver stability
            Il2CppStructArray<byte> upload = bytes;
            bool ok = ImageConversion.LoadImage(tex, upload, false);
            if (!ok || tex.width <= 2 || tex.height <= 2)
            {
                Object.Destroy(tex);
                MelonLogger.Warning($"[RPR] ImageConversion.LoadImage failed for {fileSuffix}");
                return null;
            }

            tex.filterMode = FilterMode.Bilinear;
            tex.wrapMode = TextureWrapMode.Clamp;
            return tex;
        }
        catch (System.Exception ex)
        {
            MelonLogger.Warning($"[RPR] Failed loading embedded texture {fileSuffix}: {ex.Message}");
            return null;
        }
    }

    public static void Dispose()
    {
        if (DecalMaterial != null) { Object.Destroy(DecalMaterial); DecalMaterial = null; }
        if (ParticleMaterial != null) { Object.Destroy(ParticleMaterial); ParticleMaterial = null; }
        if (SplatterAtlas != null) { Object.Destroy(SplatterAtlas); SplatterAtlas = null; }
        if (DropletTexture != null) { Object.Destroy(DropletTexture); DropletTexture = null; }
        _initialized = false;
    }

    internal static Shader FindBestAlphaShader()
    {
        string[] candidates =
        {
            "Universal Render Pipeline/Particles/Unlit",
            "Particles/Standard Unlit",
            "Sprites/Default",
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

    internal static void TryConfigureTransparent(Material mat, int renderQueue)
    {
        if (mat == null) return;
        mat.renderQueue = renderQueue;
        if (mat.HasProperty("_BaseMap")) mat.SetTexture("_BaseMap", mat.mainTexture);
        if (mat.HasProperty("_BaseColor")) mat.SetColor("_BaseColor", Color.white);
        if (mat.HasProperty("_Color")) mat.SetColor("_Color", Color.white);
        if (mat.HasProperty("_Surface"))
        {
            mat.SetFloat("_Surface", 1f);
            if (mat.HasProperty("_Blend")) mat.SetFloat("_Blend", 0f);
            if (mat.HasProperty("_ZWrite")) mat.SetFloat("_ZWrite", 0f);
            if (mat.HasProperty("_AlphaClip")) mat.SetFloat("_AlphaClip", 0f);
            if (mat.HasProperty("_SrcBlend")) mat.SetFloat("_SrcBlend", (float)UnityEngine.Rendering.BlendMode.SrcAlpha);
            if (mat.HasProperty("_DstBlend")) mat.SetFloat("_DstBlend", (float)UnityEngine.Rendering.BlendMode.OneMinusSrcAlpha);
            mat.EnableKeyword("_SURFACE_TYPE_TRANSPARENT");
            mat.DisableKeyword("_ALPHATEST_ON");
        }
        if (mat.HasProperty("_Cull")) mat.SetFloat("_Cull", 0f);
    }

    private static Texture2D BuildBloodAtlas(int atlasSize)
    {
        int cellSize = atlasSize / 2;
        // Generate in pure managed RAM (ZERO IL2CPP calls inside pixel loops!)
        var buf = new Color32[atlasSize * atlasSize];

        DrawImpactBurstCell(buf, atlasSize, cellSize, ox: 0, oy: 0, seed: 1337);
        DrawBloodPoolCell(buf, atlasSize, cellSize, ox: cellSize, oy: 0, seed: 4201);
        DrawSprayFanCell(buf, atlasSize, cellSize, ox: 0, oy: cellSize, seed: 7919);
        DrawDripStreakCell(buf, atlasSize, cellSize, ox: cellSize, oy: cellSize, seed: 9157);

        var tex = new Texture2D(atlasSize, atlasSize, TextureFormat.RGBA32, false)
        {
            name = "RPR_BloodAtlas",
            filterMode = FilterMode.Bilinear,
            wrapMode = TextureWrapMode.Clamp
        };

        // Single bulk managed -> native copy (keep readable for Quest Vulkan driver stability)
        Il2CppStructArray<Color32> upload = buf;
        tex.SetPixels32(upload);
        tex.Apply(false, false);
        return tex;
    }

    private static void DrawImpactBurstCell(
        Color32[] buf,
        int atlasSize,
        int cellSize,
        int ox,
        int oy,
        int seed)
    {
        float half = (cellSize - 1) * 0.5f;
        float invHalf = 1f / half;
        int s = seed;
        const float twoPi = 6.2831853f;

        // Precompute 16 tapered radial spikes
        const int spikeCount = 16;
        float[] spikeAngle = new float[spikeCount];
        float[] spikeLen = new float[spikeCount];
        float[] spikeInvW = new float[spikeCount];
        for (int i = 0; i < spikeCount; i++)
        {
            spikeAngle[i] = (i / (float)spikeCount) * twoPi + (NextFloat01(ref s) - 0.5f) * 0.34f;
            spikeLen[i] = 0.28f + NextFloat01(ref s) * 0.54f;
            float w = (0.045f + NextFloat01(ref s) * 0.095f) * 2.2f;
            spikeInvW[i] = 1f / w;
        }

        // Pass 1: Organic core + jagged radial cast-off spikes
        for (int y = 0; y < cellSize; y++)
        {
            float ny = (y - half) * invHalf;
            int rowBase = (oy + y) * atlasSize + ox;
            float fadeY = Clamp01((0.97f - Abs(ny)) * 20f);
            for (int x = 0; x < cellSize; x++)
            {
                float nx = (x - half) * invHalf;
                float r2 = nx * nx + ny * ny;
                if (r2 > 0.94f)
                    continue;

                float n1 = Fbm2(nx * 4.2f, ny * 4.2f, seed + 11);
                float n2 = Fbm2(nx * 8.1f + 3.7f, ny * 8.1f - 1.9f, seed + 53);

                float wx = nx + (n1 - 0.5f) * 0.14f;
                float wy = ny + (n2 - 0.5f) * 0.14f;
                float r = System.MathF.Sqrt(wx * wx + wy * wy);
                float angle = System.MathF.Atan2(wy, wx);

                float coreRadius = 0.25f + n1 * 0.16f;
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

                float alpha = Clamp01((coreRadius - r) * 18f);
                if (alpha <= 0.004f)
                    continue;

                float edgeSoft = Clamp01((0.97f - Abs(nx)) * 20f) * fadeY;
                float thickness = Clamp01(1f - r / (coreRadius > 0.08f ? coreRadius : 0.08f));
                float rimEdge = Clamp01(1f - Abs(thickness - 0.14f) * 6.5f);
                float lum = (0.95f - 0.47f * (thickness * 0.72f + n2 * 0.28f)) - rimEdge * 0.10f;

                buf[rowBase + x] = ToBloodPixel(lum, alpha * edgeSoft);
            }
        }

        // Pass 2: Stamp 48 elliptical satellite droplets & mist specks using tiny bounding boxes (600x faster!)
        for (int i = 0; i < 48; i++)
        {
            float a = NextFloat01(ref s) * twoPi;
            bool isMist = i >= 24;
            float dist = isMist
                ? 0.36f + NextFloat01(ref s) * 0.52f
                : 0.28f + NextFloat01(ref s) * 0.48f;
            float dirX = System.MathF.Cos(a);
            float dirY = System.MathF.Sin(a);
            float rad = isMist
                ? 0.011f + NextFloat01(ref s) * 0.020f
                : 0.020f + NextFloat01(ref s) * 0.046f;
            float stretch = isMist
                ? 1.0f + NextFloat01(ref s) * 0.65f
                : 1.3f + NextFloat01(ref s) * 1.1f;

            StampEllipseDrop(buf, atlasSize, cellSize, ox, oy, dirX * dist, dirY * dist, dirX, dirY, rad, stretch, lum: isMist ? 0.88f : 0.62f);
        }
    }

    private static void DrawBloodPoolCell(
        Color32[] buf,
        int atlasSize,
        int cellSize,
        int ox,
        int oy,
        int seed)
    {
        float half = (cellSize - 1) * 0.5f;
        float invHalf = 1f / half;
        int s = seed;
        const float twoPi = 6.2831853f;

        const int lobeCount = 4;
        float[] lx = new float[lobeCount];
        float[] ly = new float[lobeCount];
        float[] lr = new float[lobeCount];
        for (int i = 0; i < lobeCount; i++)
        {
            float a = (i / (float)lobeCount) * twoPi + NextFloat01(ref s) * 1.1f;
            float d = 0.16f + NextFloat01(ref s) * 0.22f;
            lx[i] = System.MathF.Cos(a) * d;
            ly[i] = System.MathF.Sin(a) * d;
            lr[i] = 0.28f + NextFloat01(ref s) * 0.16f;
        }

        for (int y = 0; y < cellSize; y++)
        {
            float ny = (y - half) * invHalf;
            int rowBase = (oy + y) * atlasSize + ox;
            float fadeY = Clamp01((0.97f - Abs(ny)) * 20f);
            for (int x = 0; x < cellSize; x++)
            {
                float nx = (x - half) * invHalf;
                if (nx * nx + ny * ny > 1.1f)
                    continue;

                float n1 = Fbm2(nx * 3.1f + 3.4f, ny * 3.1f, seed + 5);
                float n2 = Fbm2(nx * 6.0f - 2.1f, ny * 6.0f + 4.3f, seed + 41);

                float px = nx + (n1 - 0.5f) * 0.22f;
                float py = ny + (n2 - 0.5f) * 0.18f;

                float sdf = System.MathF.Sqrt(px * px + py * py) - 0.50f;
                for (int i = 0; i < lobeCount; i++)
                {
                    float dx = px - lx[i];
                    float dy = py - ly[i];
                    float di = System.MathF.Sqrt(dx * dx + dy * dy) - lr[i];
                    sdf = SmoothMin(sdf, di, 0.16f);
                }

                sdf += (n2 - 0.5f) * 0.08f;
                float alpha = Clamp01((-sdf) * 28f);
                if (alpha <= 0.004f)
                    continue;

                float depth = Clamp01((-sdf) * 2.6f);
                float meniscusT = (sdf + 0.045f) * 22f;
                float meniscus = System.MathF.Exp(-(meniscusT * meniscusT));
                float glint = Clamp01((n2 - 0.62f) * 2.6f) * depth;

                float lum = (0.92f - 0.48f * (depth * 0.72f + (1f - n1) * 0.24f)) - meniscus * 0.22f + glint * 0.18f;
                float edgeSoft = Clamp01((0.97f - Abs(nx)) * 20f) * fadeY;

                buf[rowBase + x] = ToBloodPixel(lum, alpha * edgeSoft);
            }
        }
    }

    private static void DrawSprayFanCell(
        Color32[] buf,
        int atlasSize,
        int cellSize,
        int ox,
        int oy,
        int seed)
    {
        float half = (cellSize - 1) * 0.5f;
        float invHalf = 1f / half;
        int s = seed;
        const float twoPi = 6.2831853f;
        const float halfPi = 1.5707963f;

        // 10 forward streaking comet tails fanned upward (+Y)
        const int tailCount = 10;
        float[] tAngle = new float[tailCount];
        float[] tLen = new float[tailCount];
        float[] tInvW = new float[tailCount];
        for (int i = 0; i < tailCount; i++)
        {
            float spread = (i / (float)(tailCount - 1) - 0.5f) * 1.35f + (NextFloat01(ref s) - 0.5f) * 0.16f;
            tAngle[i] = halfPi + spread;
            tLen[i] = 0.72f + NextFloat01(ref s) * 0.72f;
            tInvW[i] = 1f / ((0.042f + NextFloat01(ref s) * 0.068f) * 1.9f);
        }

        // Pass 1: Ragged fan core & streaking tails
        for (int y = 0; y < cellSize; y++)
        {
            float ny = (y - half) * invHalf;
            float oyLocal = ny + 0.64f;
            if (oyLocal < -0.34f)
                continue;

            int rowBase = (oy + y) * atlasSize + ox;
            float fadeY = Clamp01((0.97f - Abs(ny)) * 20f);
            for (int x = 0; x < cellSize; x++)
            {
                float nx = (x - half) * invHalf;
                float streaks = Fbm2(nx * 5.8f, ny * 2.4f, seed + 61);
                float px = nx + (streaks - 0.5f) * 0.12f;
                float py = oyLocal + (streaks - 0.5f) * 0.08f;

                float dist = System.MathF.Sqrt(px * px + py * py);
                float angle = System.MathF.Atan2(py, px);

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

                float alpha = Clamp01((maxReach - dist) * 16f);
                if (alpha <= 0.004f)
                    continue;

                if (py < -0.18f)
                    alpha *= Clamp01((py + 0.34f) * 6.2f);
                if (dist > 0.45f)
                {
                    float breakup = Fbm2(nx * 9.5f, ny * 4.5f, seed + 83);
                    alpha *= Clamp01(1.35f - dist * 0.65f + (breakup - 0.5f) * 0.9f);
                }

                float depth = Clamp01(1f - dist / (maxReach > 0.12f ? maxReach : 0.12f));
                float lum = 0.96f - 0.48f * (depth * 0.72f + streaks * 0.22f);
                float edgeSoft = Clamp01((0.97f - Abs(nx)) * 20f) * fadeY;

                buf[rowBase + x] = ToBloodPixel(lum, alpha * edgeSoft);
            }
        }

        // Pass 2: Stamp 64 directional comet droplets & fine mist using bounding boxes
        for (int i = 0; i < 64; i++)
        {
            float spread = (NextFloat01(ref s) - 0.5f) * 1.65f;
            float a = halfPi + spread;
            float dist = 0.20f + System.MathF.Pow(NextFloat01(ref s), 0.78f) * 1.44f;
            float dirX = System.MathF.Cos(a);
            float dirY = System.MathF.Sin(a);
            float cx = dirX * dist * 0.68f;
            float cy = -0.64f + dirY * dist;
            bool fine = i >= 28;
            float rad = fine
                ? 0.010f + NextFloat01(ref s) * 0.018f
                : 0.018f + NextFloat01(ref s) * 0.038f;
            float stretch = 1.6f + NextFloat01(ref s) * 2.1f;

            StampEllipseDrop(buf, atlasSize, cellSize, ox, oy, cx, cy, dirX, dirY, rad, stretch, lum: fine ? 0.90f : 0.60f);
        }
    }

    private static void DrawDripStreakCell(
        Color32[] buf,
        int atlasSize,
        int cellSize,
        int ox,
        int oy,
        int seed)
    {
        float half = (cellSize - 1) * 0.5f;
        float invHalf = 1f / half;

        for (int y = 0; y < cellSize; y++)
        {
            float v = y / (float)(cellSize - 1);
            float sway = System.MathF.Sin(v * 9.738937f + 0.6f) * 0.08f
                       + (Fbm2(v * 3.8f, 1.3f, seed + 19) - 0.5f) * 0.14f;

            float pinch = 0.72f + 0.46f * Fbm2(v * 6.5f, 4.1f, seed + 37);
            float baseWidth = (0.16f - 0.06f * v) * pinch;
            if (v < 0.22f)
            {
                float beadY = (v - 0.10f) / 0.11f;
                float inside = 1f - beadY * beadY;
                float bulb = inside > 0f ? System.MathF.Sqrt(inside) : 0f;
                baseWidth = 0.06f + 0.28f * bulb;
            }
            else if (v < 0.29f)
            {
                float neckT = (v - 0.22f) / 0.07f;
                baseWidth = 0.09f + (baseWidth - 0.09f) * neckT;
            }

            float topFade = Clamp01((1f - v) * 9.0f);
            float bottomFade = Clamp01(v * 26f);

            float sideSway = 0.26f + System.MathF.Sin(v * 5.2f) * 0.04f;
            float sideActive = Clamp01((v - 0.38f) * 4.5f) * Clamp01((1f - v) * 7.5f);
            float sideWidth = (v < 0.44f && v > 0.35f) ? 0.085f : 0.055f + (1f - v) * 0.04f;

            int rowBase = (oy + y) * atlasSize + ox;
            float invBaseW = 1f / (baseWidth > 0.02f ? baseWidth : 0.02f);

            for (int x = 0; x < cellSize; x++)
            {
                float nx = (x - half) * invHalf;

                float dMain = Abs(nx - sway);
                float alphaMain = Clamp01((baseWidth - dMain) * 30f) * topFade * bottomFade;

                float dSide = Abs(nx - sideSway);
                float alphaSide = Clamp01((sideWidth - dSide) * 32f) * sideActive * 0.85f;

                float alpha = alphaMain > alphaSide ? alphaMain : alphaSide;
                if (alpha <= 0.004f)
                    continue;

                float edgeNorm = Clamp01(dMain * invBaseW);
                float lum = v < 0.24f
                    ? 0.42f + 0.52f * edgeNorm * edgeNorm
                    : 0.60f + 0.36f * edgeNorm;
                if (v < 0.16f && v > 0.08f && nx < sway - 0.02f && nx > sway - 0.16f)
                    lum = Clamp01(lum + 0.16f);

                buf[rowBase + x] = ToBloodPixel(lum, alpha);
            }
        }
    }

    private static void StampEllipseDrop(
        Color32[] buf,
        int atlasSize,
        int cellSize,
        int ox,
        int oy,
        float cx,
        float cy,
        float dirX,
        float dirY,
        float rad,
        float stretch,
        float lum)
    {
        float half = (cellSize - 1) * 0.5f;
        float invHalf = 1f / half;
        float bound = rad * stretch + 0.03f;

        int minX = (int)System.MathF.Floor(((cx - bound) + 1f) * half);
        int maxX = (int)System.MathF.Ceiling(((cx + bound) + 1f) * half);
        int minY = (int)System.MathF.Floor(((cy - bound) + 1f) * half);
        int maxY = (int)System.MathF.Ceiling(((cy + bound) + 1f) * half);

        if (minX < 1) minX = 1;
        if (minY < 1) minY = 1;
        if (maxX > cellSize - 2) maxX = cellSize - 2;
        if (maxY > cellSize - 2) maxY = cellSize - 2;

        float invStretch = 1f / stretch;
        for (int y = minY; y <= maxY; y++)
        {
            float dy = (y - half) * invHalf - cy;
            int rowBase = (oy + y) * atlasSize + ox;
            for (int x = minX; x <= maxX; x++)
            {
                float dx = (x - half) * invHalf - cx;
                float proj = (dx * dirX + dy * dirY) * invStretch;
                float perp = -dx * dirY + dy * dirX;
                float scaled = System.MathF.Sqrt(proj * proj + perp * perp);
                float sa = Clamp01((rad - scaled) * 68f);
                if (sa <= 0.01f)
                    continue;

                byte newA = ToByte(sa);
                int idx = rowBase + x;
                if (newA > buf[idx].a)
                {
                    buf[idx] = ToBloodPixel(lum, sa);
                }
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
                float wobble = (Fbm2(nx * 3.5f + 1.2f, ny * 3.5f + 2.7f, 307) - 0.5f) * 0.12f;
                float r = System.MathF.Sqrt(nx * nx * 0.92f + ny * ny * 1.18f) + wobble;

                float alpha = Clamp01((0.88f - r) * 9.5f);
                if (alpha <= 0.004f)
                    continue;

                float core = Clamp01(1f - r / 0.88f);
                float lum = 1.0f - 0.36f * core * core * 0.65f;
                buf[rowBase + x] = ToBloodPixel(lum, alpha);
            }
        }

        var tex = new Texture2D(size, size, TextureFormat.RGBA32, false)
        {
            name = "RPR_BloodDrop",
            filterMode = FilterMode.Bilinear,
            wrapMode = TextureWrapMode.Clamp
        };
        Il2CppStructArray<Color32> upload = buf;
        tex.SetPixels32(upload);
        tex.Apply(false, false);
        return tex;
    }

    private static Color32 ToBloodPixel(float lum, float alpha)
    {
        float cl = Clamp01(lum);
        return new Color32(
            ToByte(cl),
            ToByte(cl * 0.90f),
            ToByte(cl * 0.90f),
            ToByte(alpha));
    }

    private static byte ToByte(float v)
    {
        if (v <= 0f) return 0;
        if (v >= 1f) return 255;
        return (byte)(v * 255f + 0.5f);
    }

    private static float Clamp01(float v) => v < 0f ? 0f : (v > 1f ? 1f : v);

    private static float Abs(float v) => v < 0f ? -v : v;

    private static float SmoothMin(float a, float b, float k)
    {
        float h = Clamp01(0.5f + 0.5f * (b - a) / k);
        return (b + (a - b) * h) - k * h * (1f - h);
    }

    // Fast 2-octave pure C# value noise (8x faster than 4-octave UnityEngine.Mathf noise)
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
