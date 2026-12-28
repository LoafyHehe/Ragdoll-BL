using Il2CppInterop.Runtime.InteropTypes.Arrays;
using UnityEngine;

namespace RagdollPlayerRealistic;

/// <summary>
/// Generates a high-resolution procedural 2x2 blood atlas (512x512 Quest / 1024x1024 PCVR)
/// using fast Il2CppStructArray&lt;Color32&gt; uploads and multi-octave fBM turbulence noise.
/// Zero external asset bundles, zero pink shaders on Quest/PCVR.
/// Atlas cells:
///   0 (0,0): High-velocity impact splatter burst with tapered tendrils &amp; crisp satellites
///   1 (1,0): Thick wet blood pool with undulating border, clot eddies &amp; dark meniscus rim
///   2 (0,1): Directional spray fan / smear with elongated comet tails &amp; mist specks
///   3 (1,1): Organic meandering wall drip trail feeding a plump hanging tear bead
/// </summary>
public static class ProceduralBloodAssets
{
    public const int DefaultAtlasSize = 512;

    public static int CurrentAtlasSize { get; private set; } = DefaultAtlasSize;

    // Richer, higher-contrast real blood palette:
    // Arterial (bright oxygenated crimson), Venous (deep maroon-oxblood), Dried (dark burgundy-brown)
    public static readonly Color ArterialColor = new Color(0.62f, 0.018f, 0.016f, 0.96f);
    public static readonly Color VenousColor = new Color(0.24f, 0.008f, 0.010f, 0.97f);
    public static readonly Color DriedColor = new Color(0.11f, 0.008f, 0.008f, 0.90f);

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
        // Smoothly darken and dull fresh wet blood toward dried iron-oxide burgundy over time
        float dryBlend = age01 * age01;
        float r = Mathf.Lerp(wetColor.r, DriedColor.r, dryBlend);
        float g = Mathf.Lerp(wetColor.g, DriedColor.g, dryBlend);
        float b = Mathf.Lerp(wetColor.b, DriedColor.b, dryBlend);
        float a = Mathf.Clamp01(alpha * Mathf.Lerp(1.0f, 0.80f, dryBlend));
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
        float pad = 2.5f / Mathf.Max(CurrentAtlasSize, 64);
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
        int targetSize = atlasSize >= 768 ? 1024 : 512;
        if (_initialized &&
            CurrentAtlasSize == targetSize &&
            DecalMaterial != null &&
            ParticleMaterial != null &&
            SplatterAtlas != null &&
            DropletTexture != null)
        {
            return;
        }

        Dispose();
        CurrentAtlasSize = targetSize;

        SplatterAtlas = BuildBloodAtlas(targetSize);
        DropletTexture = BuildLiquidDropletTexture(64);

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

    private static Texture2D BuildBloodAtlas(int atlasSize)
    {
        int cellSize = atlasSize / 2;
        var pixels = new Il2CppStructArray<Color32>(atlasSize * atlasSize);

        // Cell 0 (0,0): High-velocity impact splatter burst with tapered tendrils & crisp satellites
        DrawImpactBurstCell(pixels, atlasSize, cellSize, ox: 0, oy: 0, seed: 1337);
        // Cell 1 (1,0): Thick wet blood pool with undulating border & coagulated clot eddies
        DrawBloodPoolCell(pixels, atlasSize, cellSize, ox: cellSize, oy: 0, seed: 4201);
        // Cell 2 (0,1): Directional spray fan / smear with elongated comet tails & mist specks
        DrawSprayFanCell(pixels, atlasSize, cellSize, ox: 0, oy: cellSize, seed: 7919);
        // Cell 3 (1,1): Organic meandering wall drip trail feeding a plump tear bead
        DrawDripStreakCell(pixels, atlasSize, cellSize, ox: cellSize, oy: cellSize, seed: 9157);

        var tex = new Texture2D(atlasSize, atlasSize, TextureFormat.RGBA32, true)
        {
            name = "RPR_BloodAtlas",
            filterMode = FilterMode.Bilinear,
            wrapMode = TextureWrapMode.Clamp
        };
        tex.SetPixels32(pixels);
        // Upload mipmapped texture to GPU & free CPU-side buffer immediately
        tex.Apply(true, true);
        return tex;
    }

    private static void DrawImpactBurstCell(
        Il2CppStructArray<Color32> pixels,
        int atlasSize,
        int cellSize,
        int ox,
        int oy,
        int seed)
    {
        float half = (cellSize - 1) * 0.5f;
        float invHalf = 1f / half;
        int s = seed;

        // 16 irregular tapered radial cast-off spikes / tendrils
        const int spikeCount = 16;
        float[] spikeAngle = new float[spikeCount];
        float[] spikeLen = new float[spikeCount];
        float[] spikeWidth = new float[spikeCount];
        for (int i = 0; i < spikeCount; i++)
        {
            spikeAngle[i] = (i / (float)spikeCount) * Mathf.PI * 2f + (NextFloat01(ref s) - 0.5f) * 0.34f;
            spikeLen[i] = 0.28f + NextFloat01(ref s) * 0.56f;
            spikeWidth[i] = 0.045f + NextFloat01(ref s) * 0.095f;
        }

        // 52 crisp satellite droplets & mist specks oriented radially outward
        const int satCount = 52;
        float[] satX = new float[satCount];
        float[] satY = new float[satCount];
        float[] satDirX = new float[satCount];
        float[] satDirY = new float[satCount];
        float[] satRad = new float[satCount];
        float[] satStretch = new float[satCount];
        for (int i = 0; i < satCount; i++)
        {
            float a = NextFloat01(ref s) * Mathf.PI * 2f;
            bool isMist = i >= 26;
            float dist = isMist
                ? 0.38f + NextFloat01(ref s) * 0.54f
                : 0.30f + NextFloat01(ref s) * 0.48f;
            satDirX[i] = Mathf.Cos(a);
            satDirY[i] = Mathf.Sin(a);
            satX[i] = satDirX[i] * dist;
            satY[i] = satDirY[i] * dist;
            satRad[i] = isMist
                ? 0.009f + NextFloat01(ref s) * 0.020f
                : 0.018f + NextFloat01(ref s) * 0.046f;
            satStretch[i] = isMist
                ? 1.0f + NextFloat01(ref s) * 0.7f
                : 1.25f + NextFloat01(ref s) * 1.15f;
        }

        for (int y = 0; y < cellSize; y++)
        {
            float ny = (y - half) * invHalf;
            int rowBase = (oy + y) * atlasSize + ox;
            for (int x = 0; x < cellSize; x++)
            {
                float nx = (x - half) * invHalf;

                // Domain-warped coordinates break up any circular/synthetic outline
                float wx = nx + (Fbm(nx * 3.6f, ny * 3.6f, seed + 11) - 0.5f) * 0.16f;
                float wy = ny + (Fbm(nx * 3.6f + 7.1f, ny * 3.6f + 2.3f, seed + 29) - 0.5f) * 0.16f;
                float r = Mathf.Sqrt(wx * wx + wy * wy);
                float angle = Mathf.Atan2(wy, wx);

                float edgeNoise = Fbm(nx * 5.2f + 1.7f, ny * 5.2f - 0.9f, seed + 53);
                float coreRadius = 0.25f + edgeNoise * 0.17f;

                for (int i = 0; i < spikeCount; i++)
                {
                    float da = WrapAngleDelta(angle - spikeAngle[i]);
                    float w = spikeWidth[i];
                    if (da < w * 2.2f)
                    {
                        float t = 1f - da / (w * 2.2f);
                        float spikeProfile = t * t * t * spikeLen[i];
                        // Subtle breakup along spike length
                        float tipMod = 0.72f + 0.52f * edgeNoise;
                        float candidate = 0.18f + spikeProfile * tipMod;
                        if (candidate > coreRadius) coreRadius = candidate;
                    }
                }

                float aa = 18f;
                float alpha = Mathf.Clamp01((coreRadius - r) * aa);

                // Crisp elliptical satellite droplets tapering outward
                for (int i = 0; i < satCount; i++)
                {
                    float dx = nx - satX[i];
                    float dy = ny - satY[i];
                    float rad = satRad[i];
                    // Fast bounding reject
                    if (Mathf.Abs(dx) > rad * 2.6f || Mathf.Abs(dy) > rad * 2.6f)
                        continue;

                    float proj = dx * satDirX[i] + dy * satDirY[i];
                    float perp = -dx * satDirY[i] + dy * satDirX[i];
                    float scaled = Mathf.Sqrt((proj / satStretch[i]) * (proj / satStretch[i]) + perp * perp);
                    float sa = Mathf.Clamp01((rad - scaled) * 75f);
                    if (sa > alpha) alpha = sa;
                }

                // Coagulated depth shading: thick dark core, slightly brighter translucent rim
                float depthNoise = Fbm(nx * 7.5f, ny * 7.5f, seed + 97);
                float thickness = Mathf.Clamp01(1f - r / Mathf.Max(coreRadius, 0.08f));
                float rimEdge = Mathf.Clamp01(1f - Mathf.Abs(thickness - 0.14f) * 6.5f);
                float lum = Mathf.Lerp(0.95f, 0.48f, thickness * 0.72f + depthNoise * 0.28f) - rimEdge * 0.10f;
                float edgeSoft = SmoothBorderFade(nx, ny);

                pixels[rowBase + x] = ToBloodPixel(lum, alpha * edgeSoft);
            }
        }
    }

    private static void DrawBloodPoolCell(
        Il2CppStructArray<Color32> pixels,
        int atlasSize,
        int cellSize,
        int ox,
        int oy,
        int seed)
    {
        float half = (cellSize - 1) * 0.5f;
        float invHalf = 1f / half;
        int s = seed;

        // 4 overlapping organic side lobes create realistic pooling contours
        const int lobeCount = 4;
        float[] lx = new float[lobeCount];
        float[] ly = new float[lobeCount];
        float[] lr = new float[lobeCount];
        for (int i = 0; i < lobeCount; i++)
        {
            float a = (i / (float)lobeCount) * Mathf.PI * 2f + NextFloat01(ref s) * 1.1f;
            float d = 0.16f + NextFloat01(ref s) * 0.22f;
            lx[i] = Mathf.Cos(a) * d;
            ly[i] = Mathf.Sin(a) * d;
            lr[i] = 0.28f + NextFloat01(ref s) * 0.16f;
        }

        for (int y = 0; y < cellSize; y++)
        {
            float ny = (y - half) * invHalf;
            int rowBase = (oy + y) * atlasSize + ox;
            for (int x = 0; x < cellSize; x++)
            {
                float nx = (x - half) * invHalf;

                float warpX = (Fbm(nx * 2.8f + 3.4f, ny * 2.8f, seed + 5) - 0.5f) * 0.24f;
                float warpY = (Fbm(nx * 2.8f, ny * 2.8f + 6.1f, seed + 17) - 0.5f) * 0.24f;
                float px = nx + warpX;
                float py = ny + warpY;

                // Smooth-min union of main disc and merged side lobes
                float dMain = Mathf.Sqrt(px * px + py * py) - 0.50f;
                float sdf = dMain;
                for (int i = 0; i < lobeCount; i++)
                {
                    float dx = px - lx[i];
                    float dy = py - ly[i];
                    float di = Mathf.Sqrt(dx * dx + dy * dy) - lr[i];
                    sdf = SmoothMin(sdf, di, 0.16f);
                }

                // Scalloped meniscus variation from higher-frequency turbulence
                float scallop = (Fbm(nx * 6.5f - 2.1f, ny * 6.5f + 4.3f, seed + 41) - 0.5f) * 0.09f;
                sdf += scallop;

                float alpha = Mathf.Clamp01((-sdf) * 28f);

                // Internal clot eddies & thick wet center shading with crisp meniscus rim
                float eddies = Fbm(nx * 4.8f + warpX * 1.4f, ny * 4.8f + warpY * 1.4f, seed + 73);
                float depth = Mathf.Clamp01((-sdf) * 2.6f);
                float meniscus = Mathf.Exp(-Mathf.Pow((sdf + 0.045f) * 24f, 2f));
                float glint = Mathf.Clamp01((eddies - 0.62f) * 2.8f) * depth;

                float lum = Mathf.Lerp(0.92f, 0.44f, depth * 0.72f + (1f - eddies) * 0.24f);
                lum = lum - meniscus * 0.22f + glint * 0.18f;

                float edgeSoft = SmoothBorderFade(nx, ny);
                pixels[rowBase + x] = ToBloodPixel(lum, alpha * edgeSoft);
            }
        }
    }

    private static void DrawSprayFanCell(
        Il2CppStructArray<Color32> pixels,
        int atlasSize,
        int cellSize,
        int ox,
        int oy,
        int seed)
    {
        float half = (cellSize - 1) * 0.5f;
        float invHalf = 1f / half;
        int s = seed;

        // 10 forward streaking comet tails fanned upward (+Y)
        const int tailCount = 10;
        float[] tAngle = new float[tailCount];
        float[] tLen = new float[tailCount];
        float[] tWidth = new float[tailCount];
        for (int i = 0; i < tailCount; i++)
        {
            float spread = (i / (float)(tailCount - 1) - 0.5f) * 1.35f + (NextFloat01(ref s) - 0.5f) * 0.16f;
            tAngle[i] = Mathf.PI * 0.5f + spread;
            tLen[i] = 0.72f + NextFloat01(ref s) * 0.72f;
            tWidth[i] = 0.042f + NextFloat01(ref s) * 0.068f;
        }

        // 68 directional teardrop droplets fanning outward from impact origin
        const int dropCount = 68;
        float[] dX = new float[dropCount];
        float[] dY = new float[dropCount];
        float[] dDirX = new float[dropCount];
        float[] dDirY = new float[dropCount];
        float[] dRad = new float[dropCount];
        float[] dStretch = new float[dropCount];
        for (int i = 0; i < dropCount; i++)
        {
            float spread = (NextFloat01(ref s) - 0.5f) * 1.65f;
            float a = Mathf.PI * 0.5f + spread;
            float dist = 0.20f + Mathf.Pow(NextFloat01(ref s), 0.78f) * 1.48f;
            dDirX[i] = Mathf.Cos(a);
            dDirY[i] = Mathf.Sin(a);
            dX[i] = dDirX[i] * dist * 0.68f;
            dY[i] = -0.64f + dDirY[i] * dist;
            bool fine = i >= 30;
            dRad[i] = fine
                ? 0.008f + NextFloat01(ref s) * 0.018f
                : 0.016f + NextFloat01(ref s) * 0.040f;
            dStretch[i] = 1.6f + NextFloat01(ref s) * 2.2f;
        }

        for (int y = 0; y < cellSize; y++)
        {
            float ny = (y - half) * invHalf;
            int rowBase = (oy + y) * atlasSize + ox;
            for (int x = 0; x < cellSize; x++)
            {
                float nx = (x - half) * invHalf;

                // Shift fan origin near bottom-center so smear shoots forward cleanly
                float oxLocal = nx;
                float oyLocal = ny + 0.64f;

                float warp = (Fbm(nx * 4.5f, ny * 3.0f, seed + 13) - 0.5f) * 0.14f;
                float px = oxLocal + warp;
                float py = oyLocal + (Fbm(nx * 3.2f + 4.1f, ny * 4.2f, seed + 27) - 0.5f) * 0.10f;

                float dist = Mathf.Sqrt(px * px + py * py);
                float angle = Mathf.Atan2(py, px);

                float streaks = Fbm(px * 6.0f, py * 2.2f, seed + 61);
                float maxReach = 0.24f + streaks * 0.18f;

                for (int i = 0; i < tailCount; i++)
                {
                    float da = WrapAngleDelta(angle - tAngle[i]);
                    float w = tWidth[i];
                    if (da < w * 1.9f)
                    {
                        float t = 1f - da / (w * 1.9f);
                        float reach = 0.14f + t * t * t * tLen[i] * (0.72f + 0.54f * streaks);
                        if (reach > maxReach) maxReach = reach;
                    }
                }

                // Tear open the tail gently so it looks like ragged flying liquid instead of a solid triangle
                float alpha = Mathf.Clamp01((maxReach - dist) * 16f);
                if (py < -0.18f)
                    alpha *= Mathf.Clamp01((py + 0.34f) * 6.2f);
                if (dist > 0.45f)
                {
                    float breakup = Fbm(nx * 10.5f, ny * 5.0f, seed + 83);
                    alpha *= Mathf.Clamp01(1.35f - dist * 0.65f + (breakup - 0.5f) * 0.9f);
                }

                // Directional comet droplets & fine arterial mist
                for (int i = 0; i < dropCount; i++)
                {
                    float dx = nx - dX[i];
                    float dy = ny - dY[i];
                    float rad = dRad[i];
                    if (Mathf.Abs(dx) > rad * 4.0f || Mathf.Abs(dy) > rad * 4.0f)
                        continue;

                    float proj = dx * dDirX[i] + dy * dDirY[i];
                    float perp = -dx * dDirY[i] + dy * dDirX[i];
                    float scaled = Mathf.Sqrt((proj / dStretch[i]) * (proj / dStretch[i]) + perp * perp);
                    float sa = Mathf.Clamp01((rad - scaled) * 78f);
                    if (sa > alpha) alpha = sa;
                }

                float depth = Mathf.Clamp01(1f - dist / Mathf.Max(maxReach, 0.12f));
                float lum = Mathf.Lerp(0.96f, 0.48f, depth * 0.72f + streaks * 0.22f);
                float edgeSoft = SmoothBorderFade(nx, ny);

                pixels[rowBase + x] = ToBloodPixel(lum, alpha * edgeSoft);
            }
        }
    }

    private static void DrawDripStreakCell(
        Il2CppStructArray<Color32> pixels,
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
            // v = 0 at bottom tip (thick hanging bead), v = 1 at top origin (thin trail)
            float v = y / (float)(cellSize - 1);

            // Organic meandering gravity path driven by low-frequency noise
            float sway = Mathf.Sin(v * Mathf.PI * 3.1f + 0.6f) * 0.08f
                       + (Fbm(v * 3.8f, 1.3f, seed + 19) - 0.5f) * 0.14f;

            // Varying stream thickness with realistic necking right above the hanging bead
            float pinch = 0.72f + 0.46f * Fbm(v * 6.5f, 4.1f, seed + 37);
            float baseWidth = Mathf.Lerp(0.16f, 0.10f, v) * pinch;
            if (v < 0.22f)
            {
                float beadY = (v - 0.10f) / 0.11f;
                float bulb = Mathf.Sqrt(Mathf.Clamp01(1f - beadY * beadY));
                baseWidth = Mathf.Lerp(0.06f, 0.34f, bulb);
            }
            else if (v < 0.29f)
            {
                // Thin pinched neck connecting trail to the heavy drop bead
                float neckT = (v - 0.22f) / 0.07f;
                baseWidth = Mathf.Lerp(0.09f, baseWidth, neckT);
            }

            float topFade = Mathf.Clamp01((1f - v) * 9.0f);
            float bottomFade = Mathf.Clamp01(v * 26f);

            // Faint secondary micro-streak alongside the main drip
            float sideSway = 0.26f + Mathf.Sin(v * 5.2f) * 0.04f;
            float sideActive = Mathf.Clamp01((v - 0.38f) * 4.5f) * Mathf.Clamp01((1f - v) * 7.5f);
            float sideWidth = 0.055f + (1f - v) * 0.04f;
            if (v < 0.44f && v > 0.35f)
                sideWidth = 0.085f;

            int rowBase = (oy + y) * atlasSize + ox;
            for (int x = 0; x < cellSize; x++)
            {
                float nx = (x - half) * invHalf;

                float dMain = Mathf.Abs(nx - sway);
                float alphaMain = Mathf.Clamp01((baseWidth - dMain) * 30f) * topFade * bottomFade;

                float dSide = Mathf.Abs(nx - sideSway);
                float alphaSide = Mathf.Clamp01((sideWidth - dSide) * 32f) * sideActive * 0.85f;

                float alpha = alphaMain > alphaSide ? alphaMain : alphaSide;

                // Plump wet droplet bead shading (darker convex core + crisp glossy highlight edge)
                float edgeNorm = Mathf.Clamp01(dMain / Mathf.Max(baseWidth, 0.02f));
                float lum = v < 0.24f
                    ? Mathf.Lerp(0.42f, 0.94f, edgeNorm * edgeNorm)
                    : Mathf.Lerp(0.60f, 0.96f, edgeNorm);
                if (v < 0.16f && v > 0.08f && nx < sway - 0.02f && nx > sway - 0.16f)
                    lum = Mathf.Min(1.0f, lum + 0.16f); // tiny wet specular bead glint

                pixels[rowBase + x] = ToBloodPixel(lum, alpha);
            }
        }
    }

    /// <summary>
    /// Crisp 64x64 liquid droplet texture designed for ParticleSystemRenderMode.Stretch.
    /// Horizontally symmetric with subtle organic turbulence so fast jets read as wet crimson ribbons
    /// rather than puffy arcade spheres.
    /// </summary>
    private static Texture2D BuildLiquidDropletTexture(int size)
    {
        var pixels = new Il2CppStructArray<Color32>(size * size);
        float half = (size - 1) * 0.5f;
        float invHalf = 1f / half;

        for (int y = 0; y < size; y++)
        {
            float ny = (y - half) * invHalf;
            int rowBase = y * size;
            for (int x = 0; x < size; x++)
            {
                float nx = (x - half) * invHalf;

                // Slight symmetric oval keeps stretched billboards crisp in every direction
                float wobble = (Fbm(nx * 3.5f + 1.2f, ny * 3.5f + 2.7f, 307) - 0.5f) * 0.12f;
                float r = Mathf.Sqrt(nx * nx * 0.92f + ny * ny * 1.18f) + wobble;

                float alpha = Mathf.Clamp01((0.88f - r) * 9.5f);
                // Darker thick liquid center with bright translucent crimson edge
                float core = Mathf.Clamp01(1f - r / 0.88f);
                float lum = Mathf.Lerp(1.0f, 0.64f, core * core * 0.65f);

                pixels[rowBase + x] = ToBloodPixel(lum, alpha);
            }
        }

        var tex = new Texture2D(size, size, TextureFormat.RGBA32, false)
        {
            name = "RPR_BloodDrop",
            filterMode = FilterMode.Bilinear,
            wrapMode = TextureWrapMode.Clamp
        };
        tex.SetPixels32(pixels);
        tex.Apply(false, true);
        return tex;
    }

    private static Color32 ToBloodPixel(float lum, float alpha)
    {
        float clampedLum = Mathf.Clamp01(lum);
        byte r = (byte)Mathf.Clamp(Mathf.RoundToInt(clampedLum * 255f), 0, 255);
        byte g = (byte)Mathf.Clamp(Mathf.RoundToInt(clampedLum * 0.90f * 255f), 0, 255);
        byte b = (byte)Mathf.Clamp(Mathf.RoundToInt(clampedLum * 0.90f * 255f), 0, 255);
        byte a = (byte)Mathf.Clamp(Mathf.RoundToInt(Mathf.Clamp01(alpha) * 255f), 0, 255);
        return new Color32(r, g, b, a);
    }

    private static float SmoothBorderFade(float nx, float ny)
    {
        float edge = Mathf.Max(Mathf.Abs(nx), Mathf.Abs(ny));
        return Mathf.Clamp01((0.97f - edge) * 20f);
    }

    private static float SmoothMin(float a, float b, float k)
    {
        float h = Mathf.Clamp01(0.5f + 0.5f * (b - a) / k);
        return Mathf.Lerp(b, a, h) - k * h * (1f - h);
    }

    private static float WrapAngleDelta(float d)
    {
        d = Mathf.Abs(d) % (Mathf.PI * 2f);
        return d > Mathf.PI ? Mathf.PI * 2f - d : d;
    }

    // Fast deterministic 4-octave fractal Brownian motion value noise (no UnityEngine.Mathf.PerlinNoise allocations)
    private static float Fbm(float x, float y, int seed)
    {
        float value = 0f;
        float amp = 0.5f;
        float freq = 1f;
        for (int i = 0; i < 4; i++)
        {
            value += amp * ValueNoise(x * freq, y * freq, seed + i * 31);
            freq *= 2.03f;
            amp *= 0.5f;
        }
        return value;
    }

    private static float ValueNoise(float x, float y, int seed)
    {
        int ix = Mathf.FloorToInt(x);
        int iy = Mathf.FloorToInt(y);
        float fx = x - ix;
        float fy = y - iy;
        // Smoothstep interpolation
        float ux = fx * fx * (3f - 2f * fx);
        float uy = fy * fy * (3f - 2f * fy);

        float a = Hash01(ix, iy, seed);
        float b = Hash01(ix + 1, iy, seed);
        float c = Hash01(ix, iy + 1, seed);
        float d = Hash01(ix + 1, iy + 1, seed);

        return Mathf.Lerp(Mathf.Lerp(a, b, ux), Mathf.Lerp(c, d, ux), uy);
    }

    private static float Hash01(int x, int y, int seed)
    {
        unchecked
        {
            int h = x * 374761393 + y * 668265263 + seed * 1442695041;
            h = (h ^ (h >> 13)) * 1274126177;
            h ^= h >> 16;
            return (h & 0x7FFFFFFF) / 2147483647f;
        }
    }

    private static float NextFloat01(ref int state)
    {
        unchecked
        {
            state = state * 1664525 + 1013904223;
            return ((state >> 8) & 0xFFFF) / 65535f;
        }
    }
}
