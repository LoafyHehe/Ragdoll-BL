using System;
using BoneLib;
using MelonLoader;
using UnityEngine;
using Object = UnityEngine.Object;
using Random = UnityEngine.Random;

namespace RagdollPlayerRealistic;

/// <summary>
/// Lightweight VR-stereo-safe screen blood splatter and impact blackout overlay
/// inspired by ImpactBlackout.
/// Renders up to 2 tiny unlit alpha-blended quads parented to Player.Head
/// (zero GPU cost when clean: MeshRenderers stay disabled).
/// </summary>
public static class TraumaOverlay
{
    private const int TexSize = 128;

    private static GameObject _root;
    private static Transform _attachedHead;
    private static MeshRenderer _splatterRenderer;
    private static MeshRenderer _blackoutRenderer;
    private static Material _splatterMat;
    private static Material _blackoutMat;
    private static Texture2D _splatterTex;
    private static Texture2D _vignetteTex;

    private static float _splatterAlpha;
    private static float _blackoutAlpha;
    private static float _hitFlash;
    private static float _heartbeatPulse;
    private static bool _initialized;
    private static bool _warmUpPending;
    private static float _warmUpDelay;
    private static bool _initFailed;

    public static void OnLevelLoaded()
    {
        TearDown();
        _initFailed = false;
        _warmUpPending = true;
        _warmUpDelay = 1.8f;
    }

    public static void Clear()
    {
        _splatterAlpha = 0f;
        _blackoutAlpha = 0f;
        _hitFlash = 0f;
        _heartbeatPulse = 0f;
        ApplyRendererVisibility(0f, 0f);
    }

    public static void AddHitSplatter(float severity01, bool isHeadshot)
    {
        if (!ModConfig.IsEnabled)
            return;

        if (ModConfig.ScreenBloodOverlay)
        {
            float add = isHeadshot ? 0.92f : Mathf.Lerp(0.28f, 0.72f, Mathf.Clamp01(severity01));
            _splatterAlpha = Mathf.Clamp01(Mathf.Max(_splatterAlpha, add * 0.85f) + add * 0.30f);
            _hitFlash = Mathf.Max(_hitFlash, isHeadshot ? 0.75f : 0.42f * Mathf.Clamp01(severity01 + 0.2f));
        }

        if (ModConfig.ImpactBlackout && isHeadshot)
        {
            _blackoutAlpha = Mathf.Max(_blackoutAlpha, 0.68f);
        }
    }

    public static void AddImpactBlackout(float intensity01)
    {
        if (!ModConfig.IsEnabled || !ModConfig.ImpactBlackout)
            return;

        _blackoutAlpha = Mathf.Clamp01(Mathf.Max(_blackoutAlpha, Mathf.Clamp01(intensity01) * 0.82f));
    }

    public static void TriggerHeartbeatPulse(float strength01)
    {
        _heartbeatPulse = Mathf.Max(_heartbeatPulse, Mathf.Clamp01(strength01));
    }

    public static void Update(float dt)
    {
        if (!ModConfig.IsEnabled || (!ModConfig.ScreenBloodOverlay && !ModConfig.ImpactBlackout))
        {
            ApplyRendererVisibility(0f, 0f);
            return;
        }

        if (_initFailed)
            return;

        if (_warmUpPending)
        {
            if (Player.RigManager == null || Player.Head == null)
                return;

            _warmUpDelay -= Mathf.Clamp(dt, 0f, 0.05f);
            if (_warmUpDelay <= 0f)
            {
                _warmUpPending = false;
                EnsureInitialized();
            }
            return;
        }

        if (!_initialized)
            return;

        AttachToCurrentHead();

        // Decay transient flashes & splatters smoothly
        if (_hitFlash > 0f) _hitFlash = Mathf.Max(0f, _hitFlash - dt * 1.4f);
        if (_heartbeatPulse > 0f) _heartbeatPulse = Mathf.Max(0f, _heartbeatPulse - dt * 2.2f);
        if (_splatterAlpha > 0f) _splatterAlpha = Mathf.Max(0f, _splatterAlpha - dt * 0.085f);
        if (_blackoutAlpha > 0f) _blackoutAlpha = Mathf.Max(0f, _blackoutAlpha - dt * 0.42f);

        float bloodLoss01 = ModConfig.BleedOutSystem ? Mathf.Clamp01(1f - TraumaState.BloodVolume / 100f) : 0f;
        float steadyBloodEdge = ModConfig.ScreenBloodOverlay ? bloodLoss01 * 0.68f : 0f;
        float finalSplatter = ModConfig.ScreenBloodOverlay
            ? Mathf.Clamp01(Mathf.Max(_splatterAlpha, steadyBloodEdge) + _hitFlash * 0.35f + _heartbeatPulse * bloodLoss01 * 0.25f)
            : 0f;

        float lowBloodTunnel = (ModConfig.ImpactBlackout && ModConfig.BleedOutSystem)
            ? Mathf.Clamp01((bloodLoss01 - 0.35f) * 1.25f) + _heartbeatPulse * bloodLoss01 * 0.18f
            : 0f;
        float finalBlackout = ModConfig.ImpactBlackout
            ? Mathf.Clamp01(Mathf.Max(_blackoutAlpha, lowBloodTunnel))
            : 0f;

        ApplyRendererVisibility(finalSplatter, finalBlackout);
    }

    private static void ApplyRendererVisibility(float splatterA, float blackoutA)
    {
        if (_splatterRenderer != null && _splatterMat != null)
        {
            bool show = splatterA > 0.015f;
            _splatterRenderer.enabled = show;
            if (show)
            {
                Color c = new Color(0.68f, 0.018f, 0.018f, splatterA * 0.88f);
                SetMatColor(_splatterMat, c);
            }
        }

        if (_blackoutRenderer != null && _blackoutMat != null)
        {
            bool show = blackoutA > 0.015f;
            _blackoutRenderer.enabled = show;
            if (show)
            {
                Color c = new Color(0.06f, 0.004f, 0.006f, blackoutA * 0.90f);
                SetMatColor(_blackoutMat, c);
            }
        }
    }

    private static void SetMatColor(Material mat, Color c)
    {
        if (mat.HasProperty("_BaseColor")) mat.SetColor("_BaseColor", c);
        if (mat.HasProperty("_Color")) mat.SetColor("_Color", c);
    }

    private static void AttachToCurrentHead()
    {
        Transform head = Player.Head;
        if (head == null || _root == null)
            return;

        if (_attachedHead == head)
            return;

        _attachedHead = head;
        _root.transform.SetParent(head, false);
        _root.transform.localPosition = new Vector3(0f, 0f, 0.28f);
        _root.transform.localRotation = Quaternion.identity;
        _root.transform.localScale = Vector3.one;
    }

    private static void EnsureInitialized()
    {
        if (_initialized && _root != null)
            return;

        try
        {
            Shader shader = ProceduralBloodAssets.FindBestAlphaShader();
            if (shader == null)
            {
                _initFailed = true;
                return;
            }

            _splatterTex = BuildEdgeSplatterTexture(TexSize);
            _vignetteTex = BuildVignetteTexture(TexSize);

            _splatterMat = new Material(shader) { name = "RPR_TraumaSplatter_Mat", mainTexture = _splatterTex, color = Color.white };
            ProceduralBloodAssets.TryConfigureTransparent(_splatterMat, renderQueue: 4000);

            _blackoutMat = new Material(shader) { name = "RPR_TraumaBlackout_Mat", mainTexture = _vignetteTex, color = Color.white };
            ProceduralBloodAssets.TryConfigureTransparent(_blackoutMat, renderQueue: 4005);

            GameObject existing = GameObject.Find("RPR_TraumaOverlay");
            if (existing != null)
                Object.Destroy(existing);

            MelonLogger.Msg("[RPR] Creating trauma overlay quads...");
            _root = new GameObject("RPR_TraumaOverlay");
            Object.DontDestroyOnLoad(_root);

            _splatterRenderer = CreateOverlayQuad(_root.transform, "RPR_SplatterQuad", _splatterMat, zOffset: 0.004f, width: 0.62f, height: 0.48f);
            _blackoutRenderer = CreateOverlayQuad(_root.transform, "RPR_BlackoutQuad", _blackoutMat, zOffset: 0.0f, width: 0.66f, height: 0.52f);

            _initialized = true;
            _attachedHead = null;
            AttachToCurrentHead();
            MelonLogger.Msg("[RPR] Trauma overlay ready (VR stereo-safe, 0 idle cost).");
        }
        catch (Exception ex)
        {
            _initFailed = true;
            MelonLogger.Error($"[RPR] TraumaOverlay init failed: {ex.Message}");
            TearDown();
        }
    }

    private static MeshRenderer CreateOverlayQuad(Transform parent, string name, Material mat, float zOffset, float width, float height)
    {
        GameObject go = GameObject.CreatePrimitive(PrimitiveType.Quad);
        go.name = name;
        go.layer = 2; // Ignore Raycast
        Collider col = go.GetComponent<Collider>();
        if (col != null)
        {
            col.enabled = false;
            Object.Destroy(col);
        }

        go.transform.SetParent(parent, false);
        go.transform.localPosition = new Vector3(0f, 0f, zOffset);
        go.transform.localRotation = Quaternion.identity;
        go.transform.localScale = new Vector3(width, height, 1f);

        MeshRenderer mr = go.GetComponent<MeshRenderer>();
        mr.sharedMaterial = mat;
        mr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
        mr.receiveShadows = false;
        mr.allowOcclusionWhenDynamic = false;
        mr.enabled = false;
        return mr;
    }

    private static void TearDown()
    {
        if (_root != null) { Object.Destroy(_root); _root = null; }
        if (_splatterMat != null) { Object.Destroy(_splatterMat); _splatterMat = null; }
        if (_blackoutMat != null) { Object.Destroy(_blackoutMat); _blackoutMat = null; }
        if (_splatterTex != null) { Object.Destroy(_splatterTex); _splatterTex = null; }
        if (_vignetteTex != null) { Object.Destroy(_vignetteTex); _vignetteTex = null; }

        _splatterRenderer = null;
        _blackoutRenderer = null;
        _attachedHead = null;
        _initialized = false;
    }

    private static Texture2D BuildEdgeSplatterTexture(int size)
    {
        var buf = new Color32[size * size];
        float half = (size - 1) * 0.5f;
        float invHalf = 1f / half;

        // Soft peripheral crimson rim
        for (int y = 0; y < size; y++)
        {
            float ny = (y - half) * invHalf;
            int row = y * size;
            for (int x = 0; x < size; x++)
            {
                float nx = (x - half) * invHalf;
                float r = Mathf.Sqrt(nx * nx + ny * ny);
                float edge = Mathf.Clamp01((r - 0.52f) / 0.62f);
                float a = edge * edge * 0.72f;
                if (a > 0.004f)
                {
                    buf[row + x] = new Color32(255, 255, 255, (byte)Mathf.Clamp(a * 255f, 0f, 255f));
                }
            }
        }

        // Stamp 28 sharp peripheral splatter blobs so it looks organic, not a flat gradient
        int state = 6151;
        for (int i = 0; i < 28; i++)
        {
            float angle = Next01(ref state) * 6.2831853f;
            float dist = 0.62f + Next01(ref state) * 0.34f;
            float cx = Mathf.Cos(angle) * dist;
            float cy = Mathf.Sin(angle) * dist;
            float rad = 0.045f + Next01(ref state) * 0.11f;

            int minX = Mathf.Max(0, Mathf.FloorToInt(((cx - rad) + 1f) * half));
            int maxX = Mathf.Min(size - 1, Mathf.CeilToInt(((cx + rad) + 1f) * half));
            int minY = Mathf.Max(0, Mathf.FloorToInt(((cy - rad) + 1f) * half));
            int maxY = Mathf.Min(size - 1, Mathf.CeilToInt(((cy + rad) + 1f) * half));

            for (int y = minY; y <= maxY; y++)
            {
                float dy = (y - half) * invHalf - cy;
                int row = y * size;
                for (int x = minX; x <= maxX; x++)
                {
                    float dx = (x - half) * invHalf - cx;
                    float d = Mathf.Sqrt(dx * dx + dy * dy) / rad;
                    if (d >= 1f) continue;
                    float blobA = Mathf.Clamp01((1f - d) * 4.5f) * 0.92f;
                    byte bA = (byte)Mathf.Clamp(blobA * 255f, 0f, 255f);
                    if (bA > buf[row + x].a)
                        buf[row + x] = new Color32(255, 255, 255, bA);
                }
            }
        }

        var tex = new Texture2D(size, size, TextureFormat.RGBA32, false)
        {
            name = "RPR_TraumaSplatter",
            filterMode = FilterMode.Bilinear,
            wrapMode = TextureWrapMode.Clamp
        };
        Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppStructArray<Color32> upload = buf;
        tex.SetPixels32(upload);
        tex.Apply(false, false);
        return tex;
    }

    private static Texture2D BuildVignetteTexture(int size)
    {
        var buf = new Color32[size * size];
        float half = (size - 1) * 0.5f;
        float invHalf = 1f / half;

        for (int y = 0; y < size; y++)
        {
            float ny = (y - half) * invHalf;
            int row = y * size;
            for (int x = 0; x < size; x++)
            {
                float nx = (x - half) * invHalf;
                float r = Mathf.Sqrt(nx * nx + ny * ny);
                float a = Mathf.Clamp01((r - 0.12f) / 0.85f);
                a = Mathf.Lerp(0.32f, 1.0f, a * a);
                buf[row + x] = new Color32(255, 255, 255, (byte)Mathf.Clamp(a * 255f, 0f, 255f));
            }
        }

        var tex = new Texture2D(size, size, TextureFormat.RGBA32, false)
        {
            name = "RPR_TraumaVignette",
            filterMode = FilterMode.Bilinear,
            wrapMode = TextureWrapMode.Clamp
        };
        Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppStructArray<Color32> upload = buf;
        tex.SetPixels32(upload);
        tex.Apply(false, false);
        return tex;
    }

    private static float Next01(ref int state)
    {
        unchecked
        {
            state = state * 1664525 + 1013904223;
            return ((state >> 8) & 0xFFFF) * (1f / 65535f);
        }
    }
}
